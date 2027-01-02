# How the host answers questions

`session.answer` ([contract](protocol/v1-sessions.md#sessionanswer)) types a person's answer
into the agent's own prompt, as if it had been typed at the machine. The prompt stays
answerable at the terminal the whole time; whichever answer lands first wins. This page is
how the host does it and what it refuses.

## Transient error eligibility (#1846, classification slice)

`CopilotTurnErrors.CanRetry` accepts only the captured `session.error` data from
#1843: `errorType: query` with the exact message "No response was returned. Send
your message again to retry.", and no non-null `statusCode` or `remediation`.
Any status, remediation, code, error, retryable or retryAfter signal, even unknown
or malformed, refuses eligibility. Unknown fields and duplicate property names
also refuse; a later duplicate must not conceal a critical signal. A bare 429 or
5xx is not evidence that a retry can recover; additional transient signatures
require captured records first.
Other types (including auth, quota, policy, hook and model-call errors), missing
or reshaped fields, the session-host delivery wedge, and unknown messages are
ineligible. Network wording is not guessed; adding a network signature needs a
captured record and refusal tests first.

This predicate does not send anything or grant permission to act.

`CopilotTurnErrors.Observe` reduces a main-agent turn-ending error to immutable
host-only identity, UTC time and closed classification. Time requires a complete
ISO 8601 date and time through seconds, with `Z` or a numeric offset; missing,
time-only, date-only or offset-free timestamps cannot identify a failure.
Missing/ambiguous identity also prevents admission; a delegate, model-call or hook
error produces no observation. Only the
captured empty response is transient. Authorization/401/403, 402 and the known
session-host wedge have critical causes; every other signature is critical/unknown.
Neither arbitrary error words nor codes survive in this observation. This slice
does not wire an observer, enable retrying, or close
[the runtime follow-up](https://github.com/danswett/agent-bridge/issues/2127);
[the related request](https://github.com/danswett/agent-bridge/issues/2877) remains.

### Inert retry episode contract (#1846)

`RetryEpisode` is an internal, unwired Host.Delivery component, not an enabled
retry loop. One instance owns one session/error episode. Inputs are its session
UUID, guarded `ISessionReplier`, clock, safe log callback, and a fresh observation
callback. Observations carry the original error time, captured error data, process
identity, non-error activity version, and eligibility (live Copilot, idle, writable,
no question/trust/permission prompt). Healing, any new activity/person reply,
process restart, or lost eligibility permanently stops that instance. A new error
alone must not change the activity version or create another episode.

Automatic slots are 30, 90 and 180 seconds from the original error. Owner sends
use the same counter but may run sooner. Admission consumes one of three attempts,
even on failure, and five minutes expires the original episode using monotonic
elapsed time. Each send types exactly `continue` through existing guarded
`ReplyAsync`, with host-only `RequireIdle`; it never answers a prompt.
The caller supplies a request UUID and the previously captured `NextAttempt`.
In-flight exclusion, spent UUIDs and the expected attempt prevent an owner press,
duplicate call or stale automatic slot from sending that attempt twice; the replier
also deduplicates the UUID. Cancellation prevents further admissions, not undoing
an already admitted delivery. Unconfirmed/refused/failed delivery ends the episode.
Safe snapshots/logs expose attempt number, time, owner/auto reason and outcome;
neither raw error text nor the replier's reason is copied.

**Final-effect fence (#2126):** each admitted retry carries a host-only
`ReplyRequest.StillCurrent` callback, ignored by JSON readers and writers. The
Copilot replier checks it after its typing queue and last awaited screen read,
then via `KeyPlan.Proceed` after the injector's own queue, before any keys.
The fence checks the episode, activity, process incarnation, cancellation and
eligibility again. The replier also rechecks its source, process inspector, G5,
launch hold, target guard and transcript. A retry must not answer a question,
trust prompt or permission confirmation; existing screen checks remain in force.
Ordinary replies carry no fence and keep their existing behavior.
An invalidated fence reports `stale`, retained as `RetryStop.Changed`, not a generic
delivery failure. An already cancelled or expired episode keeps that terminal reason.

Observation and availability callbacks run outside the episode lock. They must
be cheap, fresh and non-reentrant, and tolerate the constructor's two observations.
Cancellation prevents keys not yet admitted by the fence; it cannot undo keys
already admitted. The replier must await actual typing completion (including the
injector's worker handling), not return early on cancellation: the episode keeps
its in-flight exclusion until that delivery settles.

Nothing enables retries at runtime here. Production ownership, timers, owner Retry
wiring, protocol visibility and staged healing remain #2127/#1846 follow-up work.
Existing G5, #67 and replier guards are unchanged.

### Inert durable recovery journal

`RecoveryJournal` stores UUIDs, normalized 64-hex digests, times and closed outcomes; never agent words or answer keys.
Observe before claiming. Distinct identical failures within 30 minutes stay repeated; rereading an event does not.
One flushed claim/event and three/session/30 minutes survive restarts, progress and failed delivery.
Unset/uncertain outcomes never replay; five-minute-old events cannot claim. An exclusive lease guards read/modify/atomic replacement.
Validated no-op/refused accesses also flush advancing clock watermarks; failed persistence returns `Audit`.
Missing/corrupt/locked/oversized/unwritable history or rollback refuses; full history never evicts live rows.
Explicit create-new provisioning never resets missing history. No production caller/sends; runtime wiring is separate.
[Home](https://github.com/danswett/agent-bridge/issues/2127) / [related](https://github.com/danswett/agent-bridge/issues/2877).

## Person CLI: ordinary approval (#2491 C3)

`agent-bridge-host approve <session> <question> <request-uuid> <approve|deny> [--profile <name>]`

Run from the person's own terminal. It displays the actual current prompt and choices before sending one bound answer, never an answer to a replacement question.
Only existing `LocalClient` `hello`, `session.get` and `session.answer` are used; no provider collectors, device keys, new credentials or arbitrary-operation command.
Supply a non-nil UUID for this intent; keep it only for that same session/question/choice. The command never retries automatically or retargets a request.
`AgentAncestry.Inside` checks fresh, complete ancestry before connecting and immediately before submitting. Agent children and unknown/partial ancestry fail closed.
Only an ordinary main-session Copilot approval's single `decision` choice is supported. Missing, stale, changed, delegated, at-machine, truncated, escaped, trust, form and unsupported shapes/choices are refused.
An approval with `input` (P9a) prints it under "It runs:" after the message, and is refused if it would mislead a terminal, as its message is. Approve then sends `inputShown` (`QuestionInputs.Shown`, the vectors in [v1-sessions.md](protocol/v1-sessions.md)) to a host offering `sessions.approveInput`; Deny, and a host without it, send none.
Exit 0 means delivered; 3 means unconfirmed (including a lost/malformed post-submit response); 4 means refused/stale/busy/unavailable; 2 means invalid syntax. Raw host reasons are not printed.
This section states C3's minimum person contract; [S4 cut C1](design/host-cli-s4-evidence.md#c1---reconcile-the-person-cli-action-transport-and-caller-contract) at `0ebc6673898fd1d8b66d98bf7e356a9644a15eeb` is still a proposed follow-up, not a landed contract. Relay-only person-device trust/escaped approval and full S4/live qualification remain separate.

## What can be answered

| Agent | Question | Answered |
|---|---|---|
| Copilot CLI | `ask_user` with no form or list: free text, or a `requestedSchema` with no fields the host can read (empty, not an object, or with a property that is not an object) | Refused, `answerAtMachine`: there is no form on screen to hold its keys to (below), or one the host cannot read |
| Copilot CLI | `ask_user` form (`requestedSchema`): `choice` (`type: string` with `enum` or `oneOf`), `boolean`, `multi` (`type: array`, items `anyOf` or `enum`), `text`, `number`, any number of fields | Yes |
| Copilot CLI | Other words for a question that is one option list | Refused for now, before any key, and shown disabled with why (`otherUnavailable`: `otherNotSendable`; the refusal carries that `code` and sentence). The pinned box cannot yet be proved empty (below). A temporary exception to #876 |
| Copilot CLI | Other in a form of several fields, or in a checkbox list | Refused: no walk reaches it |
| Copilot CLI | The older `question` / `choices` format (any present, non-null `choices`, an empty list or blank string beside a `requestedSchema` included) | Refused, `answerAtMachine`: agent-ha-bridge never drove it, and no current build writes it |
| Copilot CLI | Permission prompts: a shell command, path access, a file edit or read, a URL, an MCP tool, a custom tool | Yes, beyond agent-ha-bridge (below): approve once or deny. Refused, `answerAtMachine`, when `permissions.remoteApproval` is off. A character not drawn where it runs and a right-to-left letter are shown escaped (#220); such an approval carries `escaped`, and Approve on it takes the two-step confirmation from a person's device this machine approved, through the relay only, or is held at the machine by `permissions.escapedApproval` (#803, [v1-sessions.md](protocol/v1-sessions.md#escaped-approvals)). Deny goes as for any approval. While other permission requests wait, such a character in the text Copilot was given for any of them, the listed one's own included, makes the listed one `answerAtMachine`, Deny included, unless it is only in a path request's access kind (#690, below) |
| Copilot CLI | Other permission prompts (hooks, memory, workflows, extensions), a request to run outside the sandbox, one whose details cannot be read | Refused, `answerAtMachine` |
| Claude Code | `AskUserQuestion`, one to four questions, each one option (`choice`) or several (`multi`, at least one, the first nine rows) | Yes |
| Claude Code | Free text in `AskUserQuestion` ("Type something else"): one question asked by itself, of one option (`choice`) or several (`multi`, beside any ticks; #42), or any question of a form whose questions all have a header (#42) | Yes, `allowOther`: up to 64 characters, each exactly one display cell wide (others are refused before any key), typed only into the prompt as it is read on screen (#7947, below) |
| Claude Code | Free text in a form with a question that has no header | Refused: no field offers `allowOther` (below) |
| Claude Code | More than four questions, a question without options, two questions with the same text, a multi-select past its ninth option, input the host cannot read | Refused, `answerAtMachine`. Claude Code refuses every one of these shapes itself before drawing a prompt (#1001, below), so only a damaged transcript reaches them |
| Claude Code | Permission prompts | Refused, `answerAtMachine`: agent-ha-bridge's hook reports them and offers only its reply box, best effort. With `permissions.claudeApproval` on: approve or deny from a person's device through the relay only ([below](#claude-permission-prompts-1003)) |
| Codex | An approval its `PermissionRequest` hook recorded (`<id>.approval.json`) | Yes: approve or deny, always `unconfirmed` (below). Its message is the whole command, fenced; a marker holding only the hook's 300-character preview (agent-ha-bridge's hook, an older host) or a command past 16,384 characters is `truncated`, and refused like any truncated question (#209). One whose `tool_input` holds anything but the command and its description (an MCP tool's `host`, a `workdir`), or a network approval (`description` `network-access <target>`), is answered at the machine (#338). One the host escaped anything in carries `escaped`, and Approve on it takes the same two-step confirmation as a Copilot permission prompt's, which names the approval's `<DecisionId>#<digest>` id (#803, #958) |
| Codex | An approval seen only in the rollout, or one agent-ha-bridge has already typed into | Refused, `answerAtMachine` |
| Codex | Its blocking question, `request_user_input` (Plan mode) | Listed, and refused: `answerAtMachine` for now (#7947). As captured on codex-cli 0.172.0 a digit selects that option and submits at once, and the list wraps, so nothing is typed into it until each key is held to the screen. Its free text is "None of the above" with notes behind Tab |

The no-fields and legacy-choices listings also carry `answerAtMachineReason: "shape"`.
Only that reason adds the card's second line, "This kind of question can only be answered at
the machine.", after "Answer at the machine · *machine*". It changes no delivery rule or
`otherUnavailable` refusal; absent and unknown reasons keep the existing single line.

These are what agent-ha-bridge answers, with two deliberate gaps and one deliberate
addition. The addition, at the user's request: Copilot's permission prompts, which
agent-ha-bridge only mirrors as an alert. The gaps: Claude's free
text in a form with a question that has no header. Its review screen reads each answer
back by its question's header, so without one the words cannot be held to what was
typed; agent-ha-bridge's own walk to "Type something" was never verified against a real
question either. Free text in one question of one option was walked live (Claude Code
2.1.340, #7947), and in one list of several options and in a form whose questions all
have a header (Claude Code 2.1.351, #42). And a Claude multi-select left
empty, which agent-ha-bridge refuses for Claude too; it can be added once walked live.

Claude's other refusals are guards, not gaps (#1001). Claude Code's own `AskUserQuestion`
schema takes one to four questions, each with two to four options (multi-select included),
question texts unique and option labels unique within a question; a call outside that is
refused by Claude Code ("Question texts must be unique, option labels must be unique within
each question") and never drawn, so nobody is sent to the machine for it. Read from Claude
Code 2.1.333's bundle, 2026-12-20. Input the host cannot read is a damaged transcript entry,
not a shape Claude asks. If a later Claude Code widens these bounds, the host keeps refusing
before any key until the new shape is walked live.

macOS and Linux do not offer `sessions.answer` yet (tmux delivery comes later); an answer
sent anyway is refused with "not supported on this platform yet".

## The keys (Copilot)

Ported from agent-ha-bridge (`hooks/decision-inject.ps1`), where each was settled against
live prompts. Every send is one attach-write-detach: a burst of characters, then, after a
pause, Enter as a keystroke of its own (a burst is a paste, and Enter inside it would not
submit). Arrows are the VT sequences `ESC [ A` / `ESC [ B` typed as characters.

* **Free text** (an `ask_user` with no form or list): not typed. It is listed `answerAtMachine`
  and refused before any key: the host types only into a form it can see on screen (below),
  and 1.0.105 draws no form for it whose rows the keys could be held to.
* **A form,** field by field in schema order, each committed with its own Enter, a write of
  its own once the screen has settled from the field's keys (below), 240 ms before the next
  field:
  * choice and boolean: Up × (N−1) to reach the top row wherever the caret was left (Up
    stops at the first option), then Down to the chosen row. A boolean is a Yes / No list.
  * multi: Up × (N−1) to the top row first, then one walk down the checkbox list, Space
    only on rows whose state must change (the default opens some ticked), each toggle its
    own send 350 ms apart; just the walk to the top and Enter when the defaults are the
    answer. An empty answer only where the field is not required and `minItems` allows it: a
    required multi needs at least one choice, for every agent (owner decision, Nov 23), and
    `Answers.Check` refuses an empty list for one before any key is planned. That Up stops at the first
    row of a checkbox list, as it does in a single-choice list, is assumed rather than
    seen live: check it on the test VM.
  * text and number: the words (a number as plain decimal, below), then, only once the session's
    screen shows them, Enter as a write of its own (#467). Typed 120 ms before their Enter,
    as option lists are, the words and the Enter reached a busy CLI as one paste, and Copilot
    1.0.105's form took the Enter as a new line in the text field: the answer sat typed but
    never submitted. Showing on screen proves the CLI has taken the words in as input of
    their own. How often the words' end already shows is counted on the field they go to:
    once the screen has changed from how it stood before the keys that open that field, and
    reads the same twice running (two reads in a row, not two reads with another between).
    Counted before, a label of the new field reading like the words could pass for them, and
    the same words given to the field before could hide them. They are counted only in that
    field's input, the rows strictly between its heading and the hints, read as one: 1.0.105
    draws a text field's input between two rules with no edge down either side, its first row
    "❯ " and the rows a long answer wraps onto indented, so the words' end can run across the
    wrap. Across the whole screen, a
    field titled "Data" over hints starting "enter" read "ae" across the two, so the words
    "ae" typed between them never showed more often and their Enter was never pressed (#510
    review). Read in less of the screen, words only ever show less, never where they are not.
    In an option list's rows, an empty Other box's placeholder ("Type your answer...", whole
    or cut short with an ellipsis) is read as the empty box it is, so words it already reads
    ("answer") show once they replace it; words that read exactly as the placeholder never
    show, and get no Enter. A text or number box draws no placeholder, so words reading so
    there are the answer.
  * Every answer, a single list or Yes/No included, goes field by field, each field its own
    writes, never batched with another's:
    its keys, held to the field they were planned for, then its Enter alone once the screen
    has settled from them (so the change awaited is the form moving on, not an option list's
    highlight repainting). The next field's keys wait for the form to move off the screen the
    Enter was pressed on. Each write is held to those rows (`KeySend.Expect`): the injector
    types nothing of it unless they still read exactly so, and every row below them is blank
    (`ScreenCheck.BlankFrom`: a console that grew after the read, with a prompt in the rows it
    gained, is refused), in the same attach, just before its first key, since a permission
    prompt can open over the form at any moment and Enter picks whatever it highlights
    (sec-510, Copilot 4478363609). The last checks before typing (step 5: agent-ha-bridge, the
    call still unanswered, no other prompt waiting, the process) are made again before each
    write, and once more when the injector holds the typing slot (`KeyPlan.Proceed`). Asks are
    told apart by their call ids: any ask other than this question waiting (a delegate's, whose
    form can read the same) refuses it before the first key and stops it after, as does the
    question being marked for the machine (`answerAtMachine`) once the slot is taken. A
    delegate that aborted, shut down or failed asks nothing any more, nor does a task
    (synchronous) delegate whose call has returned, as the session's own parser has it; a
    background delegate's run completing is not its end, since it can wake and ask again. A
    main-agent turn that ends on an error (a `session.error` other than a model call's or a
    hook's) ends the main agent's own asks and permission requests, never a delegate's, as the
    parser's `FailTurn` does. The call and the prompts waiting are kept up to date from what the
    transcript has gained since the call was validated (`CopilotCallWatch`,
    `CopilotPermissionWatch`), not searched again with that slot held; a transcript that can
    no longer be read, or is not the file read (shorter than what was read, another file in its
    place by its volume and file index on Windows or device and inode on Linux, or other bytes
    in its first 4 KiB or the 4 KiB before where the read stopped: `JsonlMark`), stops it, and
    nothing read of it is carried over. A check that fails stops
    it as any other reason does: once keys have gone, the answer is typed and unconfirmed, and
    read back later. A refused write stops everything after it.
  * The rows a field's keys or Enter are held to must show the form at that field
    (`CopilotFormScreen`, from 1.0.105's `MIo`, `Uxn`, `Da` and `Ft`), each part below the
    last: exactly one form heading, a "Copilot needs information." row right under the
    frame's top rule and one column in from it (an MCP server's elicitation is headed with its
    own name, and may have a field of the same name; the question, a field's title or an
    option reading the same are the form's own, and never counted, Copilot 4478963305), its
    frame closed by the same rule with nothing drawn under it (the CLI draws a prompt in place
    of its input box and footer, so another form or an input under it is refused, Copilot
    4479698033, and everything below is read inside the frame), the whole question under it
    (its lines, each wrapped onto as many rows as it takes: each row, read as drawn from the
    question's column, must be the question's next characters exactly, its spaces as they
    are (the question itself read with its runs of white space as one, or as written), a
    space being missing, or drawn at the next row's start, only where a row breaks. 1.0.105's
    renderer, `gVr`, breaks a line wherever Unicode line
    breaking allows, so with no space at a break the break must be one it allows: after a
    hyphen, a dash or a slash, beside a wide character, or inside a word longer than the
    frame is wide, and the next row then starts at the question's column, so "ag-" over
    " test-ops" is refused. A question broken after "ag-" was refused on a steady screen every time it
    was answered, #1123, #848; read with every space left out, "Now here" read as "Nowhere",
    #1137 review. What a break hides stays unseen: two questions that differ only by a space
    at a break, such as "ag-test-ops" and "ag- test-ops" broken after the hyphen, or "Now here"
    and "Nowhere" broken inside a word too long for the row, draw the same rows; the tab bar,
    the field's heading and the hints must still match exactly), with more than one field the tab
    bar naming exactly this form's fields in order, on one row read exactly as `Da` draws it
    (titles as written, brackets included, each ` <title> ` with a column between; the field
    being answered may be in the bar's own brackets; the bar fits the console's width less
    four columns, within the frame; a windowed bar is read as described below), the field's own
    heading (`<title ?? name>:` for a list, a Yes/No or a multi-select; the title alone,
    with no colon, for a text or number box, `Fxn` and `Lxn`; only the field being answered
    is drawn), wrapped across rows with the same exact `Drawn` comparison as the question.
    Only row-wrap spaces and Unicode line breaks are tolerated, never changed characters or
    spaces within a row. The heading ends at its last wrapped row: none of its continuation
    text is treated as input, used to prove an answer typed, or counted against an empty box.
    Under it the hints
    row (the last row ending "esc cancel" or "esc clear", with the rows it wrapped from, every part one of
    the form's hints, its spaces read as drawn but a space allowed missing where a row breaks,
    so a narrow window that breaks a hint, or a word of one, across rows still reads, #910,
    while "enteraccept" in a row is not "enter accept"): "enter accept", "ctrl+d decline" and
    Esc's, with the field's
    place by "tab next" and "shift+tab prev" when there is more than one, read from that row
    alone, since the question or the words typed may say them too. Esc's hint is "esc
    cancel", or from Copilot CLI 1.0.106 "esc clear" while a text or number box holds
    something (Esc then empties the box and cancels nothing); a list saying "esc clear" is
    not the form. Read as "esc cancel" alone, every typed answer's Enter was withheld on
    1.0.106 (#1123). 1.0.106 also draws a strip of its own above the form ("Current
    Sessions Issues Pull requests Gists"), outside the frame, not read. And no permission prompt
    drawn against the form: one ending just above its frame or drawn under it, read by its
    structure (options numbered from 1 without a gap, exactly one under the pointer or
    "Current selection:", then its key hints and its box's edge when it has them, bare or
    between a box's sides), or a numbered "1. Yes" row inside the frame below its hints. An
    agent's numbered list in the session's output above the form is not one: it has no
    pointer, and read as one it refused every answer under it. An option, or words typed,
    reading "1. Yes" are the form's own. An `ask_user` with no form
    schema is refused, `answer it at the machine`: how 1.0.105 draws one cannot be told from
    its code (its elicitations require a schema), so there is no form to hold the keys to.
    So is a form with two fields of the same heading the tab hints cannot tell apart (both
    between the first and the last): the tab bar marks the field being answered by colour
    alone, which the screen read does not carry, so a repaint while the CLI still showed the
    first could pass for the second. Wrapped headings also need unique identity: before a
    middle field's keys, the same observed heading rows must not match another middle field
    under `Drawn`, including its row-break space tolerance. For example, a space after a
    hyphen may disappear at a wrap, making otherwise different titles indistinguishable.
    Such a screen is refused; hints still distinguish first and last fields. Distinct
    drawings in a wider window remain answerable. Headings are compared exactly as drawn, their ends
    trimmed, a list's colon taken with its title as the CLI draws them together, so with no
    tab bar "Pick  one:" or "Pick one:" with a no-break space is not "Pick one:" (#1137
    review). A title whose spaces the host cannot be sure how the CLI draws (white space at
    its ends, a run of spaces, or a space of another kind, such as a no-break space) is
    refused before the first key, as is a title of
    white space alone, drawn as a blank row or a lone colon, or with a line break or another
    control character, which splits its heading across rows while the tab bar's first row
    still reads as the labels. All, like a `requestedSchema`
    encoded as JSON twice (read once, it is text, not a form), are listed `answerAtMachine`,
    so no client offers what would be refused. A heading may wrap inside a word only where
    the renderer allows it, including a word longer than the frame's content width; the
    width is the top rule less the frame's two padding columns, not a fixed console size.
    Every field's own heading and hints are checked before its keys. A bar too wide for the
    console shows only the labels around the
    field being answered, between arrows ("←" when labels are hidden before them, "→" when
    after, `Da`'s `Hfn` window). Read as exactly such a window at that field (#1554), it is accepted as the bar: the host
    checks the labels it shows, the question's message, the field's heading and its hints, and
    never refuses for width. A form that differs from the question only in a hidden title reads
    the same at the first field; each later field's bar reaches that title, and the form is
    refused there (#1137 review). Sessions the host launches open in a normal window, so their
    width is the window's (host-launch.md, Width); the screen read takes each row at the
    console buffer's full width. Copilot CLI 1.0.106's bar (`_l`, window `kHi`) shows the most
    labels that fit around the field, and where not even one fits, the field's label alone,
    wrapped over as many rows as it takes, with the arrows beside its middle row: read across
    those rows, it is the bar's window too, and accepted the same way. Before #1554 a 9-field
    card with long titles was refused as `bar-window` with "titles are too long": the check
    that found the open field was refusing every windowed bar. Three titles of full sentences at 120 columns were
    refused so live as the form gone (`bar@29`). A bar that reads as neither the whole bar
    nor a window at this field is refused (`bar`) as "this window is too narrow, or the
    question's titles too long, to check which field is open", not as the form gone: with
    the question's heading and message above it, it seldom is.
    #2190 exposed the remaining one-row heading check: the long-title Red choice, Yes/No and
    free-text card passed its windowed bar but was refused as "not at the field". The
    regression covers that shape at 80, 120 and 200 columns, all three fields, with wrapped
    headings and marked or colour-only bars. A refusal before any key leaves the question
    answerable; retry uses a fresh request and must pass all the screen checks again. The
    phone-size PWA regression retains Red, Yes and Test after a refusal, enables retry, and
    unlocks the reply box after delivery. Its WebKit demo checks the UI retry path, not a
    live iPhone-to-host delivery; that remains a separate acceptance check.
    A form taller than the session window no longer needs its question to fit on screen
    ([#5051](https://github.com/danswett/agent-bridge/issues/5051)). Before typing, the host
    verifies its message, field names/types/order and option values against the pending
    main-agent call's own `events.jsonl` arguments and the question shown to the client.
    Only that verified form may use the clipped-screen path: a bottom rule without a
    matching visible top rule, nothing below it, and the keyboard model's field heading
    and navigation hints. A list's heading and selection pointer may themselves be offscreen;
    its contiguous visible option rows and hints are accepted only when they identify one
    list field. Multiple middle list fields share next/previous hints, so without a field
    heading the host refuses before sending any selection, Tab or Enter; its own committed-field
    count does not track a person's local Tab/Shift+Tab.
    A visible conflicting elicitation heading is refused even when its top border is clipped
    or its tool name and `needs information.` suffix wrap across rows. Only a complete
    Copilot heading is exempt; a wrapped tool-name prefix is not ignored. The verified
    field heading immediately above its input is not an elicitation heading, even when a
    text/number title ends with `needs information.` or wraps across rows; a separate
    conflicting heading above that field still refuses.
    List headings are read at the form's heading
    column immediately above the options, never from an option's label, even one ending in a colon.
    A structurally recognized permission block above the input or below its hints
    still refuses, bare or framed; numbered options inside the input are not permission prompts.
    Text/number boxes still need their heading and readable input.
    A whole visible form retains the stricter checks above, including the message.
    The value/index keyboard walk, per-write call/prompt watches, screen-bound injection,
    typed-word checks and transcript confirmation remain unchanged. No console resizing,
    scrolling or live agent test is needed: the recorded 120 by 30 screen from
    #1123/#1193 is replayed with an in-memory injector. An unverified form still reports
    `tall` and lets no key go.
    What cannot be known beforehand (a permission prompt opening over a later field, or a
    long field scrolling its text box out of a short window) still stops the keys there:
    the answer is then `unconfirmed`, and its reason names the fields that were answered,
    the one typed into but not submitted, if any, and that the rest were not typed, for the
    person to finish the form at the machine. A screen that has settled
    or moved on is not enough: a permission prompt that opens before its transcript entry is
    written reads just as steady, and keys held to its own rows would go into it, the Enter
    approving what it highlights (#510 review). Anything else stops the answer there, as
    below. A field whose title is not a non-empty string has no heading to look for, so is
    never typed into this way.
  * One read is never the end (#1123): a read that does not show the form at the field the
    next keys go to is read again, every poll interval for up to 2 s (`FormRecheck`), and
    the keys go held to the first read that does; read in the middle of a redraw (streaming
    output, the conversation scrolling), the form can be half drawn. A write the worker
    refused because the screen changed, nothing of it typed, is tried again held to a fresh
        read. That wait runs from the write's first refusal, not from when it queued for the typing
        slot, and is one wait for the whole write: 2 s, and while the screen keeps changing up to 8
        s more (`BusyScreenWait`), 10 s at the longest, ended earlier once the screen stops
        changing without showing the form. The retry goes only when that read shows the form at the same field with
    the field itself (its options and pointer, or what is typed into it) drawn exactly as in
    the rows the write was held to: what changed was elsewhere on the screen, and the keys do
    the same there. A field drawn otherwise gets nothing more. Each refusal logs which check
    failed (`heading`, `bottom-rule`, `under`, `message`, `bar`, `field`,
    `field-heading`, `hints`, `prompted` or `tall`, with the row) and the screen's outline (its row count, widest
    row, blank rows, where its rules and form headings are), never what any row says.
  * A form left part answered is not left so if the host can help it (#1123; design #1135,
    section 4). The delivery waits, holding no keys and not the typing slot, while the screen
    is read every second (`ResumePoll`) for up to 60 s (`ResumeWait`); the prompt's own
    delivery slot stays held, so nothing else is typed into the session meanwhile. Only a read
    that shows this very form at the field the keys stopped at, the question still asked and
    no other prompt open, lets anything more go, and then only from that field on, every
    check made as for a first pass: no field is typed twice. A field whose keys went but not
    its Enter gets only the Enter, and only once the screen shows exactly what those keys left
    there: an option list drawn as its walk left it, the same row highlighted, or the words
    typed showing in its input whole and exactly as typed, every character compared
    (`CopilotFormScreen.Holds`; only a row-wrap break read as the question's are, never just
    their last characters, so words edited at the machine to another answer that ends the
    same get no Enter). The words are read from the column right after the input's "❯ ", so a
    leading space added or removed is a different answer. A screen read does not show a row's
    trailing spaces (the injector trims the window's padding), so words typed with one are
    never entered on resume (the form is reset), and a row showing a space after the words is
    not them; an edit at the machine that only adds spaces after the words is the one change
    a screen read cannot show. Words the input cannot be read whole in (scrolled or clipped) are not
    entered: the form is reset instead. A field whose keys may have gone in part, or whose
    walk went and never settled, or a pass whose keys were cut short, has nothing to check
    that by, and is not resumed, but is still given the whole wait before any Esc. A permission prompt
    over the form is waited out, read from the transcript (a pending permission over this
    still-open call, no other question asked), even while the session's listing shows that
    approval as its question or the form as answered at the machine; the question no longer
    asked ends it. What a resume checks is
    kept in memory for that delivery only: after a host restart, a resent answer finds the
    prompt in the attempt ledger and types nothing (its words kept while it is unconfirmed,
    step 6 below, are only read again, never resumed or typed).
  * Before the first key goes into a text or number field, on a first pass and a resume alike
    (the first field included), the screen must show that field as it opens
    (`CopilotFormScreen.Untouched`): its input's "❯ " alone, or, for a field that opens with
    its default typed in, exactly that default. Keys typed into a box add to what is there,
    so a "9" typed at the machine and an answer's "0" would be submitted as "90"; a field
    showing anything else gets no keys (`refused` on a first pass with nothing typed; on a
    resume nothing is typed, and the form is left as below, never reset). An option list or a Yes/No
    needs no such check: its keys walk from the top whatever row the pointer was left on,
    and nothing typed stays in it. A checkbox list's ticks are not read (see "What no plan
    can see"). Spaces typed at the machine into an empty box are the one thing this check
    cannot see: a screen read trims each row, so a box holding only spaces reads as its
    "❯ " alone. Answers do not clear a form's input. The separate failed-reply path
    attempts a guarded Ctrl+E, Ctrl+U cleanup ([host-replies.md](host-replies.md#the-keys-copilot));
    that sequence has fake-injector tests, but no live-CLI proof yet. Once the answer's words show in the box, a
    first pass presses their Enter only if they start the input at the column right after
    the "❯ " (`CopilotFormScreen.Begins`): spaces before them show then, and the words are
    left unsubmitted (`unconfirmed`; a resume's whole-contents check refuses them too, so the
    form is reset). This holds for a number box as well, although the CLI records one as
    `Number(text)`, which would ignore the spaces and record the same number. Only spaces
    after the words stay unseen (above).
  * The input box is drawn one of two ways (`Ud`, `iVn` in Copilot CLI 1.0.106 and 1.0.107):
    between two rules ("─"), the "❯ " at the rule's first column; or, with the CLI's prompt
    frame on (`PROMPT_FRAME`), between a row of "▄" and a row of "▀" as wide, no sides, the
    "❯ " one column in. The frame is on with no setting of the person's at all on the
    account #1123 was reported from (1.0.107; `COPILOT_PROMPT_FRAME=0` turns it off, `=1`
    on): the main prompt shows it as "▄"/"▀" rows too. Read only as two rules, an empty
    framed box was no box, so the field read as already typed into and was refused after the
    choice before it had gone (#1123). Exactly one such pair is a box: rules and frame edges
    together, two of either edge, edges of different widths, or a caret not where the frame
    puts it, are none, and the field gets no keys.
  * Not resumed within `ResumeWait` (or after three resumes that each stopped again), a form
    showing the field after its whole ones with no key of the answer in it is left as it is,
    with nothing pressed, not even Esc (#1123): the keys stopped before that field (refused
    there, typing nothing), so there is nothing in it to take back, and an Esc would only
    cancel the whole form, the fields the session took with it; on the owner's machine it did
    so, and the answer was lost. The answer is `unconfirmed` (`resume=left`), with no `code`,
    its reason naming what went and saying nothing was cancelled: "Slipgates entered
    "<field>", ... but typed nothing into "<field>", and cancelled nothing; the question is
    still open at the machine: finish it there" (the product's name from `Product.Name`).
    Otherwise (the keys or words of a field went but not its Enter, or its Enter went and the
    form never moved on) the form
    is reset: one Esc (the form's own `esc cancel`), held to rows that show this very form at
    one of its fields with that hint; a screen showing anything else gets nothing, not even
    the Esc, nor does a field whose hints say `esc clear` (1.0.106: the Esc would only empty
    the box), and the
    answer stays part answered as above. Cancelled, the session may ask the same question
    again: only once the transcript positively shows the old call closed, if it does within
    60 s (`ResetWait`), its arguments exactly the ones answered (the whole `ask_user` call
    compared in order, property by property, so any change to the message, a title, an
    option, a constraint or the order of the fields fails it), the same answer is typed into
    it afresh, once, for the same card and request, every check made again from its first
    field; that one is never reset again. A different question retires the card, and so does
    none within 60 s once the old call is positively closed: `stale`, "this question is out
    of date: ...", with `code` `formReset` (so a client says in its own words that the answer
    was never delivered: "Not sent: the session moved on from this question. Your answer was
    not delivered."), with nothing typed into whatever the session shows next. Only these two
    carry the code; a redo that itself ends stale says why in its own words. A form not seen
    to close (still asked after 60 s, a permission prompt drawn over it, or a transcript that
    cannot say) leaves it `unconfirmed` (`resume=uncancelled`), for the person to finish at
    the machine. `ResumeWait` zero turns all of this off.
  * Every answer to a Copilot form logs one line (`CopilotAnswerTrace`), whatever it ended
    in, with no word of the question, the screen or the answer: `answer-attempt v=1
    request=<8> session=<8> cli=<version> fields=<n> shape=<kind[options]+...>
    reads=<n> rereads=<n> steady=yes|no retries=<n> check=<name@row|none> taken=<k>/<n>
    stages=slot:<ms>,typed:<ms>,confirmed:<ms> total=<ms> outcome=<outcome>
    resume=<-|resumed|held|gone|redone|redone-<outcome>|replaced|stale|uncancelled|left> resumes=<n>`, the last two
    saying what became of a form left part answered and how many resumes typed into it (a
    form answered afresh that stopped again keeps what became of that, `redone-held` say,
    never plain `redone`). Its
    keys keep their order and names; new ones are only added at the end, so what reads it
    (#1132's feedback reports) keeps reading it.
  * Each new answer delivery also ends with one JSON `delivery-record/v1` line, including
    approvals and refusals before typing. Cached resends join the original attempt rather
    than creating another record. Its closed schema holds UTC receipt time, request GUID,
    a domain-separated session HMAC using the existing local attempt key (null when unavailable),
    agent, numeric CLI version, the host's version as hello reports it, bounded field kinds/option counts
    of the question answered (unknown when the session asks another by then),
    read counts (approval screen reads included), reached timing stages, elapsed time, outcome,
    reason and fields completed: a Copilot form's own count, even when delivered (the person may
    finish it at the machine), otherwise all of them once the answer was fully typed.
    It copies no question, answer, option, title, path, sender or English refusal text.
    Form failures use `form.not-shown.<CopilotFormScreen.Name>` unless the form was then resumed
    whole or asked afresh; other outcomes use fixed
    `answer.<outcome>` keys, and delivered attempts have no refusal reason. This adds no
    persistence, upload, client send id or reply recording; those remain separate slices.
    A record that cannot be written is dropped; it never changes the answer's outcome.
  * It fails closed: such an answer is not typed at all into a screen the host cannot
    read, nor words made only of spaces and line-drawing characters, which leave nothing to
    look for (`refused`, nothing typed); and a field or words that do not show, or a screen
    that does not settle, within 3 s, a screen that changed under a write and did not show the
    field as it was within 2 s, or a question no
    longer asked, leave it there, with nothing more pressed (`unconfirmed`, stage `typed`,
    for the person to finish at the machine). An Enter sent into a screen nobody has read is
    how #467 happened. What remains: keys reach the CLI in the order they were written, so a
    count taken too early can only send the words' Enter early, behind the words, which is
    reported `typed`, not `delivered`; rows are compared whole, so an animated form would be
    refused rather than typed into. An event-verified form may have its outer question
    heading offscreen, but its focused text/number field still needs its own heading
    immediately above a readable input box. Visible conflicting or ambiguous field
    headings refuse; a clipped list with no heading needs navigation hints that uniquely
    identify one list field, never the tracked field index alone. A visible other-tool elicitation
    heading refuses even without its top border or when wrapped across rows.
    Missing usable hints or an unverified clipped form still stops
    delivery. A windowed tab bar is supported (#1554); a bar the host cannot identify
    still refuses.
  * An optional text field left
    out is skipped with Enter; an option list cannot be left out, since Enter commits
    whatever its caret is on.
  * text and number with a schema `default` (#662): Copilot opens the field with the default
    already typed in, and keys typed there are added to it (`90` typed into a field that
    opened with `90` was recorded as `9090`). Nothing known here clears it, so an answer
    that is the default, as the prompt shows it, types nothing and only the field's Enter goes,
    keeping it; any other answer to the field, or none, is `refused` whole before a key goes:
    `answer at the machine (this field has a pre-filled default)`. A text field's `null` or
    empty default fills nothing in, and is typed as before; a number field's `null` default
    opens reading `null`, so it is refused like any other. A field whose default no answer can
    keep (a text field's that is not a string, such as `5` or `true`, is blank once typed or
    shows as nothing (`Invisible.Blank`: `"\u200B"`, `"\u2800"`, `"\u0301"`), which the PWA
    leaves out of an answer, as the app does white space, holds half a surrogate pair, which they
    send as U+FFFD, or is longer than one answer's text, 4 KiB; a number field's that is
    `null`, not plainly a number, or not held exactly) makes its question answered at the
    machine, rather than offered with every answer refused (#882, #921). So does a form whose
    smallest answer is over 16 KiB in the largest envelope a host takes (a 256-character
    session id): each pre-filled text or number default (a number as the number it holds,
    written the longer of the ways JavaScript and .NET write it, as the PWA and the app send
    it), every other default and every required field at its smallest
    (the shortest option, the fewest ticks, `true`, `0` or the number nearest 0 that its bounds,
    `multipleOf` and whole-number type allow, past an exclusive bound, or text
    of its minimum length; past 4 KiB, which no answer's text can be, the form is answered at
    the machine). Accepted as it is: required text that must match a `pattern` or
    `format` is counted at its minimum length, since a pattern is not solved for its shortest
    match. Such a form can be offered and its answer refused as too large; it fails closed,
    refused whole before any key, saying so. A form holding half a surrogate pair anywhere in
    its schema, which the host cannot read, is answered at the machine; such a pair in the
    question's message, in any tool call's arguments, or in any other text a transcript line
    carries, is shown as U+FFFD.
    Numbers are compared exactly, and
    one that cannot be (an exponent too large to hold, or no finite value) is refused. Copilot
    is JavaScript and holds every number as the nearest double, so a default, an answer or a
    number option it would hold as another number (`9007199254740993` becomes
    `9007199254740992`, `1e-400` becomes `0`) is refused before a key goes. A number is typed
    as plain decimal (`1e5` as `100000`): the number box drops a key that leaves its text not
    a number, and `1e` is not one; one longer than 40 characters is refused. A number
    field's string default is recorded by the CLI as `Number(text)`, so `"3"` is kept as `3`;
    only a string that is plainly a JSON number is read so. Seen in a real session for a number field; a text field is
    assumed to open the same way. Claude's and Codex's prompts take no typed field values, so
    have no such field.
  * A field's schema constraints (#766): Copilot CLI 1.0.105 draws `ask_user`'s form with
    `enforceSchemaConstraints` off, so it checks none of them and records whatever is typed.
    The host checks the answer before any key, on what it would type (text with its line breaks
    flattened, a number as the plain decimal typed), and refuses one outside them: a number's
    `minimum`, `maximum`, `exclusiveMinimum`, `exclusiveMaximum`, `multipleOf` and `integer`
    type, compared exactly; text's `minLength` and `maxLength` in UTF-16 units, `pattern` as
    JavaScript reads it and `format` `email`, `uri`, `date` and
    `date-time` with the CLI's own checks (`date-time`'s offset `Z`, `z`, `+HH:MM` or `+HHMM`; dates as real dates, where the CLI's Date.parse rolls `2026-02-30` over); a checkbox list's `minItems` and `maxItems`. A
    field whose constraints cannot be checked exactly (a bound JavaScript holds as another
    number, a pattern .NET would read differently, which includes lookbehinds, named groups,
    back-references, `\b` and `\B`, `^` or `$` followed by a quantifier (no JavaScript pattern at
    all), a quantified lookahead, a class escape beside a class's hyphen other than one first or last in the class and letter escapes such
    as `\a`), whose pre-filled default breaks them, or that carries any keyword beyond annotations and those
    checked for the input the CLI draws (an allow-list: `enum`, `oneOf`, `anyOf`, `allOf`, `not`, `const`,
    `if`, `dependent*` or an unknown keyword on a number, text or Yes/No field; on a list of choices,
    or a checkbox list's items, anything but its options, each of their own `type`; on the form, anything
    but its fields, `required` and `additionalProperties`), is answered at the machine. The CLI draws a
    number with an `enum` as a box taking any number, and a string with only `anyOf` as a text box. `\d`, `\w`
    and `\s` are written out as JavaScript's sets, ASCII digits and word characters and Unicode
    white space. All of one question's patterns share 250 ms, building and matching them alike, so an
    agent's many slow patterns cannot hold up the reading of every session: once it is spent,
    every pattern left counts as one that cannot be checked, and the question is answered at the
    machine (or the answer refused so). Text is checked both as typed and as trimmed
    (JavaScript's `trim`), and refused if either form breaks a limit: the form passes it on as
    typed, but a trim where it is recorded is not ruled out, and "  ab" is 4 typed and 2 trimmed.
    Text of only spaces, tabs or no-break spaces is checked so too, and an empty or blank answer
    to a required text field is refused, since it records no answer or might. Blank there counts
    control characters too: the host types them as spaces (`InjectableText.Collapse`), so
    `"\u0085"` would go as a space that `trim()` empties (`FieldConstraints.BlankOnceTyped`, which
    the PWA mirrors). A required text field whose default is blank so is therefore answered at
    the machine: that default is the one answer it can be given from another device, and it is
    blank. An empty default opens nothing and stays answerable. Whether Copilot trims a text box's words before recording them
    is not settled: its form passes them on as typed (`Fxn`, and `Uxn`'s accept step), but the
    native layer after it was not traced, which is why both forms are checked.
  * An option list whose `default` is present but is not one of its options, `null` included,
    opens on its Other box (`Dxn` in 1.0.105), where the walk from the top row ends a row off;
    it is refused, and shown to be answered at the machine. So are a checkbox list with no
    options (no `items` object, or one naming none) and one whose default does not name its
    options.
  * A Yes / No field whose `default` is not `true`, `false` or `null` (#768): ask_user's form
    is drawn without schema constraints, which gives its Yes / No list (`Oxn`) a third row,
    Other, and a text default opens on it. Walked from there, Yes recorded No and No reopened
    Other. It is refused, and shown to be answered at the machine.
  * Every field is read as Copilot CLI draws it, which is by its `type` alone (`cli-main.js`
    `tle` in 1.0.105): a `number` or `integer` is a number box even with an `enum` (whose Up
    and Down add or take one, so walking it as a list recorded a different number), and a
    `string` with only `anyOf` is a text box. Options come from `oneOf` before `enum`, and a
    checkbox list's from `items.anyOf` before `items.enum`, each by its `const`. A field the CLI
    would draw as something its schema does not mean (options with no `type`, a `type` it does
    not know, an option with no `const`) is never typed into, and the question is shown to be
    answered at the machine.
* **Other** (a lone option list): refused before any key for now. The walk is planned as
  agent-ha-bridge drove it (Up × (N−1), Down × N as one burst with no Enter, 400 ms for Other
  to hand over the input, then the words and Enter; agent-ha-bridge #240: Down on the last
  option opens Other at once, and an empty Enter returns to the last option), but in a live
  1.0.105 session that Down turns the Other row into a label ("Other (type your answer
  below)", `Dxn` with `onExternalFreeform`) and the words go into a box of the session's own
  (`bOe` in `pinnedFooterContent`), drawn above or below the form by the footer's mode. No
  key here is held to that box, so the host does not type into it (#510 review). The field is
  listed with `otherUnavailable: "otherNotSendable"`, so the PWA and the Windows app show Other
  disabled with "Your own answer can't be sent from here yet. Pick an option, or answer at the
  machine."; an Other answer sent anyway is refused with that sentence and `code`. This remains
  a temporary exception to #876. #908 prepares a read-only recognizer for the captured
  below-form rail box, but it does not authorize keys: the captured empty box's placeholder
  could also be a draft with the same text, and a blank row could hide trailing spaces. Other
  footer layouts and wrapped boxes are unrecognized. A later capture must establish how to
  prove the box empty before the interim can be removed.

Typed words have every control character (C0, C1, CR, LF, tab, escape) and line or
paragraph separator collapsed to a space first, and a lone surrogate replaced. The worker
writes each UTF-16 code unit as its own key down and key up with the character in
`UnicodeChar`, so an emoji is its surrogate pair as two key events and nothing passes
through a code page.

**What no plan can see.** The keys assume the prompt as the transcript describes it. Input
somebody left in it at the terminal without submitting (boxes ticked in a checkbox list,
words half-typed into a text field) is in no transcript, so the keys add to it: ticking
`b` after `a` was ticked locally submits both. The caret position is normalized (above);
ticks cannot be, short of reading the screen. Words in a text or number field can: such a
field is read before its first key, and one not as it opens gets none (above, "as it
opens"). Such an answer is never
reported as delivered: the structured record differs, so the outcome is `unconfirmed`
and the client says to check the conversation. agent-ha-bridge has the same exposure.

The keys are planned from the tool call's own arguments in the transcript, not from the
`Question` the client saw, because they depend on things a `Question` does not carry
(which rows open ticked, `minItems`, the older format). If the two
readings of the schema disagree on fields, order, types or option values, nothing is typed.

## The keys (Copilot permission prompts)

Not in agent-ha-bridge; added at the user's request. Copilot CLI (1.0.10x) draws a
permission prompt as a numbered list ("1. Yes", "2. Yes, and don't ask again for …",
"3. No, and tell Copilot what to do differently (Esc to stop)"; or for path access "1. Yes",
"2. Yes, and remember these paths for this session", …, "4. No (Esc)"). The options vary
with the kind and with what Copilot may offer, and the path prompt opens on its "remember"
option, so Enter is never pressed and no option is found by position:

* The host reads the session's screen (`agent-bridge-injector <pid> --screen`: the visible
  rows of its console, each at the buffer's full width, read-only) and takes the last block of numbered rows, numbered
  from 1 without a gap.
* **Approve once** is the one row whose label is exactly "Yes": Copilot's approve-once in
  every permission prompt. Its digit commits it directly whatever is highlighted. Every
  "Yes, and …" grants more than this request and is never chosen; a prompt without a
  single plain "Yes" is refused.
* **Deny** is a lone Escape, and only when the last row is a "No" labelled as Escape's
  ("(Esc)" or "(Esc to stop)"): both of Copilot's lists then deny with no message. A deny
  takes no text, so nothing can be typed into the "tell Copilot" box.
* Refused, nothing typed: no prompt on screen, more than nine options, a last row that is
  not a "No", or that "No" row highlighted (someone at the machine has its message box
  open, where a digit would be typed as text).
* The prompt must show what it is for above its options: the host looks, within 30 rows,
  for the start of the command (40 characters), a path's or file's last segment, the URL's
  host, or the tool's name, whitespace aside since long lines wrap. Not found is refused.
* The key is sent with every row from there through the options as read: inside the same
  attach, just before writing, the worker reads those rows again and writes nothing unless
  they all still read the same, highlight included (`fail screen 0`, `refused`, and the
  prompt stays answerable). So the "No" row selected at the machine in between stops an
  approval, and so does another prompt with the same options drawn in its place (the next
  path request, say).

Bound to the request. The question's id is `<requestId>#<digest>`, the digest a hash of
the message the client was shown. Immediately before typing, the transcript must show
that `permission.requested` with no `permission.completed` (and no session abort or
shutdown, nor, for the main agent's own request, a turn that ended on an error, as the parser's `FailTurn` has it) after it, reading exactly as shown (`stale` otherwise), and no `ask_user`
waiting (`refused`). A `permission.requested` written again for a request already waiting,
with what it asks now, replaces that request's question: the one it revises is no longer
listed or counted, and the request counts as asked again, after the others waiting, both in
the listing and in the transcript read just before typing. Copilot can have several permission requests waiting at once, one for
each of a batch of parallel tool calls, and draws one at a time; the session lists the
earliest, saying how many wait (#690). While others wait, the screen, not the order
asked, says which is drawn, and it is identified positively, never by a probe (agent-written
text, which another request's command can end in or its diff hold). The key goes only if:
* no waiting request holds a line-drawing character (U+2500-U+257F), a tab or a character
  drawn other than as it runs (`ShownText.Misleads`), in any value or any property name at any
  depth (an MCP or custom tool's dialog can draw an argument's name), so nothing the agent wrote
  can draw a part of Copilot's frame or hide what it draws;
* the options are inside one round frame whose top edge is on screen;
* every row in it above the options is this request's dialog as Copilot CLI 1.0.105 draws
  it (`CopilotDialog`): the title, a rule, each part of the body a blank row apart (a box's
  lines one to a row, exactly as given, so a wrapped line is never taken for two), and the
  question, with nothing else. Only the shell prompt (the intention, the command in a box,
  "Do you want to run this command?") and the path prompt ("Allow path access", the paths
  and any read-only directories in boxes, "Do you want to allow this?") are known so;
* every other waiting request has something drawn to check the screen against (a read naming
  no path has nothing), and none would be drawn the same (its title, body and question alike
  once all white space is gone: a box wraps a long line hard at its width, so one line on two
  rows reads like two lines, and trailing white space is not drawn);
* and this request is the earliest still waiting.

A listed prompt the host cannot tell from the others so is `answerAtMachine` while that holds:
another waiting request is drawn ahead of it (below), its kind's dialog is not one the host
knows, its own text has a run of spaces that can wrap onto a blank row, any waiting request's
text (its own included) could draw part of the frame or hide what is drawn, another waiting
request has nothing drawn to check, or one would be drawn the same
(`CopilotDialogs.Identifiable`, which mirrors the checks above). So an approval with `escaped`
listed while others wait is `answerAtMachine` (an escape is such text), unless its only escapes
are in a path request's access kind, which its dialog never draws as written: no confirmation is
offered, and Approve and Deny are both refused, until it waits alone. Being held so is not in the digest, so it is
answerable again under the same id once it can be told apart. Otherwise it is `refused` ("the machine is showing a different permission (path access,
request ed05e9d7)" when another's dialog is the one drawn, or why the screen cannot say),
and never typed for the request on screen instead: answer it at the machine. The key is
held from the frame's top edge. The transcript is checked so before the screen is read and
again after, so what the screen showed was this request while it was still waiting, and no
request that arrived meanwhile is drawn in its place. Each transcript check reconstructs the
pending requests and their order before formatting and hashing only those still waiting;
completed edits are not described again. Text parts of the dialog compare with all whitespace
removed on both sides, so a hard-wrapped URL or token still matches, but any changed non-whitespace
character does not. Boxed lines keep their exact, row-by-row comparison.
Copilot 1.0.105 keeps a queue for each
sort of prompt, in the order asked, and draws a waiting shell or other request (edit, read,
MCP, tool) first, then a hook's, then a path request, then a URL request, whichever was asked
first (`cli-main.js`: `GCn`'s queues, drawn in `cxo`'s order; `CopilotDialogs.DrawOrder`). So
the earliest waiting request is listed as answerable only when nothing waiting draws ahead of
it: a path request asked before a shell, edit, read or MCP one is `answerAtMachine` until that
is answered, and one asked before a URL request is not. A
request to run outside the sandbox, a kind not listed
above, or one whose details cannot be read is `answerAtMachine`.

Delivered when that request's `permission.completed` records `approved` for an approve.
For a deny, it is `denied-interactively-by-user` with no feedback, or what Escape on
"No (Esc to stop)" actually records (seen live with Copilot CLI 1.0.105): `cancelled`
("Session aborted") followed by the session's own `abort` of the turn. A `cancelled` with
no abort after it never counts. Anything else recorded (`approved-for-session`, a message,
the other decision), the session ending, or nothing
within 15 s is `unconfirmed`. The digit was chosen from the plain "Yes" row and checked at
the moment it was typed, which is what makes an approval once; the record confirms the
request was approved.

**Turning it off.** The host's own settings, `config.json` in its profile folder
(`agent-bridge-host whoami` prints the folder), beside the device key:

```json
{ "permissions": { "remoteApproval": false } }
```

It is on when the file or the setting is absent. A file that cannot be read, or a value
that is not `true` or `false`, turns it off, and the host logs why. It is read when
`serve` starts. Off, `hello` leaves out `sessions.approve`, every Copilot permission
prompt is `answerAtMachine`, and an approval sent anyway is refused with "approving Copilot
permission prompts from another device is turned off on this machine".

**Untested live.** Whether the screen reads the same through Windows Terminal (a pseudo
console) as through a classic console is to be checked on a real session before relying
on it; if it cannot be read, approvals are refused and nothing is typed.

## Claude permission prompts (#1003)

Off by default. With `permissions.claudeApproval` on in [config.json](host-config.md) (Windows,
not on a read-only host), `agent-bridge-host hooks install claude` (add `--profile <name>` on a host
running a profile other than `default`) registers Claude's `PermissionRequest` hook;
run setup again after changing the setting, and it removes the hook once the setting is off. A
setup migrated from agent-ha-bridge refuses `hooks install`; its hooks come from migration. The
hook needs the live credential the host issues to a session it launches (`AGENT_BRIDGE_TOKEN`,
inherited by Claude from that launch): a Claude session started on its own asks nobody, and its
prompt stays at the machine. The
hook proves the pipe it reaches is this host, then waits on it (`approval.wait`) for up to 100 s,
and the prompt is listed as the session's approval and pushed as any question is. The PWA offers
Approve or Deny on any held prompt. The Windows app and Home Assistant offer them only when the
message is drawn as written (no misleading reference, and a shape they draw as is); otherwise, as
with a line of the command shaped as a fence (below), it shows there as answered at the machine. Nothing is typed into
Claude: the hook prints the verdict.

What the credential binds: the host takes the wait only from a live session credential, refuses one
whose event names another session, and holds the prompt under that credential's session. So a
hook, or anything holding that credential, can hold prompts for its own session only, and can never
answer one: its pipe is refused like any agent's. Not stopped: a process running as this user that
can rewrite the hook pointer or replace the host image it names already holds what the token reaches.

Only an answer from a person's device through the relay settles it. One on this machine's pipe,
from Home Assistant or from an agent is refused, and the prompt keeps waiting. The prompt is listed
as `Allow **<tool>**?` over the command (or the tool's whole input) in a fenced block, so the
Windows app and Home Assistant draw it as written and offer the buttons even for `ls | sort` (#9707).
They still leave it to the machine when a line of the command is shaped as a fence (```` ``` ```` or
`~~~`). A listing longer than 300 characters (a command of about 280; tool name and escapes count), or a command that changed
since it was listed, is answered at the machine. Approve
on a prompt with escapes takes the #803 confirmation. No answer within the wait, or any failure,
prints nothing, and Claude shows its own prompt at the machine: nothing is ever allowed by default,
and nothing is remembered. Design: [claude-approval-channel.md](design/claude-approval-channel.md).

## The keys (Claude Code)

Ported from agent-ha-bridge (`Get-BridgeFormPayloads`, `Send-CopilotSessionForm`,
`Complete-DaemonClaudeAnswer`), with the same timings as Copilot's forms. Each question in
order, committed with its own Enter:

* **One option:** Down from the first row to the chosen one, then Enter. The prompt opens
  on its first row and agent-ha-bridge counts from there; whether Up stops at the top of a
  Claude list has not been seen, so the caret is not normalized as it is for Copilot.
* **Several options:** Claude numbers the rows, and a digit toggles its row wherever the
  cursor is. Each chosen row's digit is a send of its own, 350 ms apart (as one burst the
  toggles were dropped), then Down once per row, the options plus "Type something", lands
  on Submit, and Enter presses it. agent-ha-bridge verified this against Claude Code
  2.1.273: `2`, `3` and four Downs recorded "Billing, Search".
* **Words of your own** (#7947; one question of one option only). The prompt draws a row
  after its last option, numbered like one: "Type something else". As captured from
  Claude Code 2.1.340, and answered live through the host on 2.1.341 (which writes the same
  footer in lower case; it is matched by its words, in either case): Down from the last
  option lands on it; there the footer reads
  "Enter to submit" in place of "Enter to select"; words typed replace the row's label in
  place; Enter submits them and the transcript records them as the question's answer. The
  host reads the screen in the typing turn and types only if the prompt is on it exactly
  as captured (the question on one row, each option in order, the selection on the first,
  that row, the footer). Then three sends, each held to the screen by the worker just
  before its first key: Down once per option, while every row from the question to the
  footer still reads as it was read; the words, once that row is the selected one and the
  footer offers to submit; Enter, once the row reads as exactly the words. The words and
  the Enter are each held to the question's own row too, so a question in the same layout
  asked in its place is not answered. A send whose
  rows do not hold types nothing more: the answer is refused if no key had gone, and
  unconfirmed otherwise, with the prompt left for the person at the machine. Refused before any key: more than 64 characters (whether
  a long answer wraps or scrolls has not been captured), and any character not proved to be
  exactly one display cell wide. Proved by where it is, not by a table of widths (a partial
  table twice let a two-cell character through to the keys): printable ASCII, and the
  letters, digits, punctuation and symbols of Latin-1 and Latin Extended-A and -B, Greek,
  Cyrillic, the dashes, quotes and ellipsis of General Punctuation, and the currency signs,
  none of which holds a wide character. Everything else is refused whatever its width: CJK,
  fullwidth and halfwidth forms, emoji, arrows and other symbols, other scripts, a combining
  or enclosing mark, a format or control character, private use, any surrogate. Precomposed
  accented letters pass. A console in an East Asian code page may draw some of the admitted
  characters (East Asian Ambiguous) two cells wide, so the screen read also reports the
  console's output code page, read while attached. In 932, 936, 949, 950 or any double-byte
  code page, only printable ASCII is admitted and anything else is refused before any key
  (#8063). When the code page is not known (a failed read), the rule above holds alone and
  the read-back stops an answer drawn wider than typed. For one question asked by itself, the
  Enter that finishes a review screen (next) is never sent for words of your own: this prompt
  submits directly, so that Enter, bound to no screen, would have nothing of the answer to
  finish; words not recorded in time are unconfirmed.
* **Words of your own in a list of several options** (#42; one question only). As captured
  from Claude Code 2.1.351: each option is "n. [ ] label", then "Type something else" in a
  box of its own, then an unnumbered "Submit", and the footer reads "space to toggle". The
  host types only into that list as read, nothing ticked and the first option selected, and
  walks it a row at a time, each send held to the row it acts on: for each option, Space if
  it is to be ticked (held to the row selected and unticked) and Down (held to the row
  selected and ticked or not as answered); the words, once the free-text row is selected
  and the footer offers "enter to confirm"; Enter, once that row reads ticked with exactly
  the words, which moves to Submit; Enter on Submit, held also to every option and the
  free-text row reading ticked or not as answered (a tick changed at the machine in the
  gap is never sent), which sends with no review screen. The words and both Enters are
  each held to the question's own row too, so a list in the same layout asked in its
  place is not answered.
  Claude records the ticked labels in list order and then the words, joined by ", ", so
  words holding a comma, or reading as one of the options, are refused before any key.
* **Words of your own in a form of several questions** (#42). As captured from Claude
  Code 2.1.351 (walk B): a row of tabs ("Ask  Size   Toppings   Submit", a tab marked
  " √" once answered), one question drawn at a time, the next only once the one before it
  is committed, and a list's free-text row followed by "Next" in place of "Submit". After
  the last question comes a review: each answer as "Header:  answer" on a row of its own,
  then "> 1. Submit answers" and "2. Cancel". So the form is typed a step at a time, in one
  typing turn, each step planned from the screen as read then and held to it as above: the
  first step only if the screen is that question as captured (or nothing is typed and the
  answer is refused); each later one once the screen has changed and reads the same twice
  running; a question answered with an option is Down to it and Enter, held to its row
  selected and to the question's own row; and last a single Enter on the review, held to
  every answer reading back as
  Claude will record it and to "Submit answers" selected. Every question needs a header to
  be read back by, so a form with one that has none offers no `allowOther`; a list needs
  at least one tick or words (one submitted empty records nothing for it). Each question's
  words are refused before any key just as one asked by itself: more than 64 characters,
  or a character not proved one display cell wide (above), and in a list of several
  options a comma or words reading as one of the options; and a list whose answer reads
  "Not answered", which the review shows for a list left empty. Only the review's Enter
  reports the answer typed. A later step
  whose screen does not hold types nothing more: the answer is unconfirmed, with the rest
  left for the person at the machine, and the unbound review Enter (next) is never sent.
* **The review screen.** Claude can end on a screen that needs one more Enter. If nothing
  is recorded for the call 1.5 s after the keys, and the transcript still shows it
  unanswered, the host presses Enter once, with the same last checks as the answer. Never
  twice. A form answered with words of your own (above) is the exception: its review
  Enter, held to the screen, is its one Enter, and this one is never sent.

Delivered when the `tool_result` for the call's `tool_use` id records the answer typed:
every question's answer in `toolUseResult.answers` (a multi-select's labels in list order
joined by ", "), or, for a build that does not write that, `"question"="answer"` in the
result's text. A result marked `is_error` (declined), a different answer, an interrupt,
or nothing within 15 s is `unconfirmed`.

## The keys (Codex)

agent-ha-bridge's `Invoke-PendingCodexApprovals`: `y` to approve or `n` to deny, then
Enter 300 ms later, as a reply is typed. The approval is the one agent-ha-bridge's
`PermissionRequest` hook recorded in `<id>.approval.json`. The question's id is
`<DecisionId>#<digest>`: the marker's generation, and a digest of what the person is shown
(the tool, the whole command, whether it was cut, the hook's preview line, the message, and
whether it is truncated or answered at the machine), built the way a Copilot permission
prompt's is. The generation alone does not bind the command: Codex can list the same
`DecisionId` again with another command, plain, cut or escaped, and an Approve keyed by the
generation alone was typed into a command the person never saw (#958). An answer naming any
other id, a bare `DecisionId` included, is `stale`; a listed id that does not parse strictly
is refused. Immediately before
typing the host reads the marker again, rebuilds the question from that fresh read, never
from the cached listing, and types nothing unless it names this session, holds the same
generation, rebuilds to exactly the id answered, and records no attempt of
agent-ha-bridge's own (`DeliveryAttempted`). Missing, another generation or another
content is `stale`; unreadable, or anything else its own sender would reject, is
`refused`. The host only reads the
marker: it never writes, renames or removes it, so its attempt is recorded in its own
ledger (below), not in agent-ha-bridge's file. That attempt is keyed by the generation, not
the whole id, so a generation is typed into once whatever it reads as later.

An Approve on an approval carrying `escaped` also carries its confirmation (#803,
[v1-sessions.md](protocol/v1-sessions.md#escaped-approvals)), signed for the whole id. The host
checks it when the answer is taken, and again at the typing slot only once the fresh marker has
rebuilt to exactly that id, so it is checked against what the person confirmed and never
against the cached listing; what that second check can still catch is the confirmation's own
standing (its device taken off the list, its lifetime passed).

Codex records nothing that says how an approval was answered: the hook removes the marker
on the next event however it was answered, and the rollout does not name the approval. So
a typed approval is always `unconfirmed`, as agent-ha-bridge logs it ("native approval is
not confirmed"), and the client says to check the conversation.

Codex sessions are known to this host through agent-ha-bridge's hook registrations, or,
for a Codex run with `--no-daemon` (every launch from this host), from the terminal that
holds its thread's writer lock; but an approval is answerable only through the marker that
hook writes, and Codex 0.165 writes no approval request into its rollout at all (seen
live: the prompt on screen, nothing in the rollout), so without the hook an approval is not
seen. Claude sessions are found from registrations too, or else from Claude Code's own
`~/.claude/sessions/<pid>.json`; but Claude Code 2.1.312 writes an `AskUserQuestion`
`tool_use` into its transcript only once the question has been answered, so a waiting
question is seen only through agent-ha-bridge's `PreToolUse` hook (seen live: the question
on screen, the transcript silent until it was answered at the terminal; on 2.1.318 this
happens when the question is followed by parallel `tool_use` blocks in the same message, and
the host then showed no question and, after ten minutes, "Not responding"). Design (#3838,
not built): the host's own `claude/ask` notice records the question from the hook, and it is
shown `answerAtMachine` and never typed (step 5 below). Answering them
therefore needs its Claude or Codex adapter installed (with its
daemon stopped, or G5 refuses). Its Codex hook writes the approval marker only after
reaching Home Assistant (`Enter-BridgeAdapterSession`); without that, an approval is seen
at most in the rollout, and answered at the machine.

A Claude question is over when the transcript has a `tool_result` with the call's id, read before or
after the call's own entry (Claude Code can write a result first when calls run in parallel; a
result read first is remembered, so the call is not asked when its entry follows). A second,
timestamp-less copy of the same result, which Claude Code also writes, changes nothing. An answer
sent after the result is refused `stale` and never typed (step 5), and a client drops the question
when the host's next snapshot or update no longer lists it. The question's message lists each
question's option descriptions under that question's own text, not in one list for all.

## Before and after typing

In order, for every answer:

1. Platform, then agent-ha-bridge (below).
2. The session is live and its current question has the id the client sent (`stale`
   otherwise); the question is not `answerAtMachine`; the agent and question kind are
   supported; `Answers.Check` passes.
3. One answer or reply per session at a time, through the `DeliveryGate` that replies
   ([host-replies.md](host-replies.md)) share (`busy` for a different request; a resend of
   the request being typed waits for its outcome instead). Every request UUID's outcome,
   whatever it was (`stale`, `refused` and `busy` included, but not a refusal because the host
   is stopping, below), is remembered for 15 minutes
  and returned for a resend, which types nothing. So is the outcome of a prompt's first
   answer, for any request that says the same thing (the same fields and text) for the
   same session and question, from the same sender (the channel's peer; a second device
   gets the plain refusal, and so does the same text from any other sender, so a guess
   cannot be told from a miss): a phone that reloaded sends it under a
   new UUID, and gets the first outcome instead of the refusal in step 6 (#1093). An
   `unconfirmed` one is read again from the session each time (step 9), so it turns
   `delivered` once recorded; while it is not, the retry (under the same UUID or a new one, at
   any stage) is told only that nothing was typed again, because it repeats an answer already
   typed once (`DeliveryReasons.AnswerNotConfirmed`, shown by the clients inside their own
   unconfirmed line); the stage still says how far the first got. A call that arrives while
   the first is still being admitted joins that one delivery: there is one delivery per prompt.
   A request id belongs to the sender, session and question it was first admitted for
   (decided with the admission itself): another sender, or the same id under another question,
   replaying it gets the answer a request of its own would, never the first's outcome or
   progress. That
   record is kept while the prompt's claim is, in the host's memory and, since #1159 slice 0, in
   the attempt ledger (step 6), so it survives a restart: a host that starts finds a prompt's
   first answer there, with its sender, hash and outcome, and while it is `unconfirmed` reads it
   again as above, so a retry is told the same before a restart as after it. It never covers an
   answer that typed nothing, nor a different answer. A request UUID's own outcome is also kept
   in the ledger for its 15 minutes, with the sender, session and question it was admitted for;
   after a restart, a UUID the ledger knows (by its receipt, or by a claim with no outcome yet)
   asked for by anyone else, or under another session or question, is a request of its own as
   above, so it gets exactly what an unknown UUID with the same answer would and cannot be
   probed. An entry from before slice 0 has no owner and is nobody's.
4. The session's process is still the live agent process; it does not run elevated
   (integrity level High or above, or unreadable, is refused).
5. One answer is typed at a time across sessions, and its turn is taken before these last
   checks: agent-ha-bridge again, the question still not `answerAtMachine`, then the agent's
   own record: for Copilot, the tool call's start is there and no `human_response.recorded`,
   `tool.execution_complete` or session abort/shutdown follows it, it is still among the asks
   waiting (a turn that ended on an error closes it with nothing on its call), and no other
   prompt waits (another ask, by its call id, or a permission request: `refused`), all made
   again before each later write (above) (for a permission prompt, the request as above, then
   the screen); for Claude, the `AskUserQuestion` `tool_use` is there, in the
   session's own entries, with no `tool_result` or interrupt after it; for Codex, the
   approval marker as above (`stale` otherwise). Identity, never time. A Claude question
   known only from the hook (#3838) has no `tool_use` entry, so it is never typed: it stays
   `answerAtMachine` until the transcript writes the same `tool_use_id`, which replaces it
   and is then checked here as any other. The hook event is not authenticated, so it never
   drives keys.
6. The prompt is claimed in the host's attempt ledger, `answer-attempts.json` in its
   profile folder, written through to disk. A prompt already claimed (by any request,
   before or after a restart; the same answer sent again gets the first outcome before it
   gets here, step 3) or a ledger that cannot be read or written is `refused`:
   agent-ha-bridge's rule that a prompt gets one attempt (`Start-CopilotDecisionAttempt`,
   `DeliveryAttempted`), since nobody can say what a half-typed prompt holds. A claimed
   question is listed as `answerAtMachine`. If the host stopped after claiming but before
   recording the outcome, a resend of that request within 15 minutes is `unconfirmed`:
   keys may have gone, and the host must not say it refused or type them again.
   A failed write is retryable: it refuses that request, the next one re-reads the file and keeps every
   claim held in memory. A file that is not JSON at all heals by itself (#7828): it is kept
   as evidence, `answer-attempts.json.corrupt-<UTC time>` beside it (the newest 3 kept, older
   ones deleted), and a new ledger is written in its place with a floor, the time it healed,
   kept across restarts (as version 2, which an earlier build refuses rather than miss the
   floor). Every question asked at or before the floor counts as claimed (`answerAtMachine`),
   as does one whose transcript line carried no time (its time is only when the host read it),
   so nothing perhaps half typed is typed again; a question asked after it can be answered
   from another device. The host log names the kept file, and the account's devices are told.
   If that fails, nothing is typed until the next start tries again.
   A file that is JSON but not a ledger this build can read (an unknown version, an invalid
   entry) refuses every answer on every session, each question reading `answerAtMachine`, and
   a restart does not clear it. The host log names the file ("the record of answers already
   typed (...) could not be read, so nothing is typed"). That file is left byte for byte as it
   is, on purpose: an unknown version may be a newer build's ledger after a rollback, and
   nothing in it is guessed. Until it is repaired or taken away by hand nothing is typed from
   another device; taking it away forgets every claim in it, so a prompt that was claimed and
   perhaps half typed could then be answered a second time. The ledger's
   refusal reasons can name a question's label or field names (never answer text), and its folder's
   ACL lets the Codex sandbox group read it; the ledger holds no answer's words. Each claim and
   receipt keeps the sender, session and question it was admitted for (step 3), and a claim keeps
   a hash of the answer (its fields and text) and the answer's first result (outcome and
   stage), updated as a read settles it (step 9). The hash is HMAC-SHA-256 under this install's
   key, `private\answer-key` (below; never in the ledger's folder, never logged), with the key's
   id beside it, so nobody who can read the ledger can confirm a guess at a short answer (a
   choice, a yes, a PIN) by hashing it. With no key to be had (it can't be made or read, or the
   folder is readable by anyone else, when the key is deleted too), nothing may rely on a hash:
   every answer is `refused` before any key as one the machine can't keep safely (below). A hash
   made with a key since lost or replaced, or a plain one written by an earlier build, is never
   taken for the same answer, and its entry is nobody's. A plain hash is also dropped from the
   file when the ledger is first read, every claim kept; until that write succeeds nothing is
   typed, and each later look tries it again. A key file that isn't a key is replaced by a new one.

   While a Copilot form's or Claude answer is `unconfirmed`, the claim also keeps what reading
   it again needs (the agent, transcript path, call or tool-use id and read offset) and a key to
   the answer's words, which are kept apart, on Trust's conditions (#1161): in
   `private\answer-words.json` under the profile folder, a folder whose ACL is protected and
   grants this user and SYSTEM alone (0700, and 0600 for the file, elsewhere), checked before
   every write; the text as sent and nothing else, written to a temporary file in that folder and
   renamed over the old one. The words go at the first of: any result but `unconfirmed`; the
   claim released; its question gone (after one last read of its record, so an answer recorded at
   the machine still settles); and 24 hours after they were typed. A question is gone on what is
   known, never on what is missing: its session listed asking another question (unless discovery
   is held for its agent, `ISessionSource.Held`), or its session removed, as the source announces.
   A session merely not listed (not yet found after a restart, or unaccounted for while its agent
   is held) keeps the words, for at most their 24 hours. A host
   that starts deletes leftover temporary files, words past those exits and words no claim
   refers to. A delete that fails fails closed: the claim no longer has words, so a retry is told
   only that nothing was typed again and is never read from them; the delete is tried again at
   every write, before every bound check and at every start, and until it succeeds the words
   still count against the bounds. At most 32 answers' words are kept, 16 KiB each and 256 KiB in
   all; an answer past a bound, or while the folder can be read by anyone else, is `refused`
   before any key with `DeliveryReasons.CannotHoldAnswer` ("the machine can't keep this answer
   safely until it's confirmed, so nothing was typed; answer at the machine"), and nothing kept is
   evicted or cut. Copilot permission prompts and Codex approvals are not read again, so they
   keep no words. The words go nowhere else: not to a log, an error message, a reply or the
   relay (the canary test in `AnswerFlowTests`).
7. The worker types the plan. Nothing written (it could not start, attach or open the
   console input) is `refused`, and releases the claim. Anything after its first write that
   is not a clean finish (the worker died, hung, or the console closed) is `unconfirmed`,
   never retried, and the claim stands.
8. Up to 15 s, the transcript after the point read in step 5 is watched for that call, looked
   at again as soon as the file watcher hears it written and every 250 ms whatever it hears,
   as for replies. For
   Copilot, `delivered` only when the session recorded the answer typed: the structured
   `human_response.recorded` content field by field (choices by value, words with
   whitespace runs collapsed, lists as sets), or, for free text only, the rendered
   `User responded: …`. A form, even of one field, needs the structured record: its
   rendering trims, renders `a=x, b=y` (equally `a="x, b=y"`), and cannot tell options
   `x`, `x ` and `pick=x` apart. A different record, an error, a skip, the session
   ending, or nothing is `unconfirmed` with the reason. Claude and Codex as above. An
   `unconfirmed` reason states only the fact (a refusal may say "answer at the machine"), and
   an exception's text goes to the host's log only, as for replies
   ([host-replies.md](host-replies.md), "What a reason says").
   Every `unconfirmed` answer says its `stage`: `typed` when nothing was recorded for the
   call (the keys reached the prompt, but it may not have been submitted), `recorded` when
   something else was (#467).
9. A repeat of a request settled `unconfirmed` (a client's resend after a reconnect), in the
   same host run or, while its words are kept (step 6), after a restart, reads
   the same call's record again from the same point, and types nothing. An answer recorded
   since, the one typed (submitted at the machine, or recorded late), makes the request
   `delivered` from then on; another makes it `recorded`. Only that call is read, so a newer
   question is never answered, and nothing is ever typed twice. That holds however the
   answer came to be `unconfirmed`, an interrupted injection included. A Copilot record whose
   completion has not followed it gets a second from when a read first found it, as it does
   while first watched, for a completion saying the call failed; after that the record alone
   decides. A form's completion found before its structured answer waits for that answer, up
   to the 15 s a first watch allows, from when a read first found the record. Those waits are
   made within the read, so the one resend a client makes per reconnect settles it.
   Copilot and Claude; Codex records nothing to read.

A planned stop blocks new deliveries and waits up to 15 seconds for admitted typing and its
confirmation to finish. If that wait expires the host stays running; it does not abandon the
worker, and a restart that was waiting goes on. A resend of an already admitted answer waits for its
outcome even during the stop. A new request refused because the host is stopping typed nothing,
so it is not remembered (in memory or in the attempt ledger): if the stop is then refused, the
same request sent again is delivered. A worker that failed unexpectedly is ended, and stops are
refused until its exit is proven, so its keys can never land in a later question across a
restart; a failure whose worker cannot be proven gone refuses stops for the rest of that host run.

Progress and timings work as for replies ([host-replies.md](host-replies.md#progress-and-timings)):
`received` before step 1, `typed` (never `working`: a question holds the session) once step
7's keys have all gone, and one `answer <id> timings (ms after …)` log line per answer.
`recorded` is the agent's timestamp on Copilot's `human_response.recorded` (or the call's
completion) for an `ask_user`; other prompts' records have none the host reads yet, so it is
absent for them.

## agent-ha-bridge (design G5)

While agent-ha-bridge's daemon is active for this user the host offers no `sessions.answer`
in `hello` (computed per `hello`) and refuses every answer with the reason, checked when the
request arrives and again just before typing. There is no override. It is active when any
of these is found:

* a mutex in this logon session's `Local\` namespace (`\Sessions\<n>\BaseNamedObjects`,
  listed with `NtQueryDirectoryObject`) named `AgentBridgeDaemon[_<hex id>]` (the daemon),
  `CopilotBridgeSupervisor[_<hex id>]` (its supervisor) or `CopilotBridgeDaemon[_<hex id>]`
  (older installs);
* the same names opened directly for every scheduled task named `AgentBridgeDaemon_<id>`,
  `AgentBridgeDaemon` or `CopilotBridgeDaemon`, plus the unsuffixed names;
* such a task in the Running state.

If neither the namespace listing nor the task scheduler can be read, it counts as active.

## The injector worker

`agent-bridge-injector.exe <pid>` reads the plan on stdin and types it, reporting
`writing <n>` (flushed) before every console write, so the host always knows whether a key
may have landed. A send may carry screen rows and their text, written only if every row
still reads so. `agent-bridge-injector.exe <pid> --screen` types nothing and prints the
visible rows, each at the console buffer's full width (the width the agent draws to, wider
than the window where a screen clamps it), then where the cursor is and the console's output
code page. `agent-bridge-injector.exe <pid> --widen <n> <created>`
types nothing either: only while the process is still the one created then (held open
throughout), it makes the console's buffer at least n columns wide and prints the width (the
host does not call it now: launches take the window's own width, host-launch.md, Width). It is a separate process because Windows ends every process attached to
a console when that console's window closes (spike S1). It ignores Ctrl+C, re-registering
after each attach. One worker runs at a time. The host only reads everything else: it
never writes, locks, renames or deletes anything the agents or agent-ha-bridge own.

## Deploying on Windows

```powershell
dotnet publish src/AgentBridge.Host -c Release -r win-x64 --self-contained false -o <dir>
dotnet publish src/AgentBridge.Injector -c Release -r win-x64 -o <dir>   # NativeAOT; needs the VS C++ tools
<dir>\agent-bridge-host.exe sign-in --relay <url>
<dir>\agent-bridge-host.exe serve
```

`agent-bridge-injector.exe` must sit beside `agent-bridge-host.exe`; the host is published
without it (a NativeAOT executable is self-contained and cannot be a reference of a
framework-dependent one), so publish both into the same folder. Without it every answer is
refused, saying so. The host logs at start whether answering is on, and why not.
