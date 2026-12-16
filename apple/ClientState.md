# Apple client state

## Session names

A host-provided display title can override the original title. A blank rename
clears the override. The editor belongs to the session and connection where
it opened. A removed or reconnected machine requires a new editor. An
unconfirmed rename must be checked against the host before trying again.

## Conversation history

Earlier turns are read in pages of up to 20. The detail view retains at most
500 turns in memory. A cursor applies to one session on one host connection.
A reconnect invalidates the cursor. Past decisions are read-only and a
response to an earlier prompt stays with that prompt.

## Delivery context

A queue deferral describes why the host is waiting. It gives no delivery
guarantee for any individual message. The client selects advice from known
reasons and keeps unknown text out of the advice. Formatted message headers
may be hidden for readability. Matching an owner message also requires an
unambiguous request ID and exact UTF-16 body length.

## Queue state

The client retains up to 100 entries per session in memory, with the local
text taking precedence over a matching preview. A complete, durable snapshot
can show that an entry left the queue. If the host disappears, the entry
remains uncertain. An inbox receipt has a separate state. None of these
transitions triggers delivery or replay.

## Session counts and filtering

A partial reconnect suppresses a new snapshot until every expected machine
is live. The iOS app group snapshot holds counts, time and an optional demo
flag. Its contents become stale after five minutes. Session links can open
only the complete or waiting list. The Needs You filter remembers answered
rows in memory until cleared and drops offline and ended sessions.

## Dictation input

The OS 26 audio tap uses a bounded stream and stops on input changes.
Only the unchanged draft can receive text. A stale caret falls back to
the end of the draft. Invalid ranges cannot split a character.

## Dictation sessions

One composer at a time can record on iOS and macOS 26. The analyzer uses
on-device speech recognition and can request a language download. Tentative
words replace the preview. Only finalized words reach the draft after Stop.
Losing the active window during recording cancels the session.

## Mac process isolation

Local chats pass prompts through stdin. The client tracks one child per
runner in memory and checks the session ID before accepting a resumed turn.
