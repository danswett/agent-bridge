# Feedback bundle (Windows)

What the Windows app gathers for "Send feedback" (#738), before it is sealed ([feedback.md](protocol/feedback.md))
and uploaded. Code: `src/AgentBridge.App.Core/Feedback`; `FeedbackDialog` is the Windows UI. The review screen shows
`FeedbackBundle.Text` and the sender seals `FeedbackBundle.CanonicalBytes`, which are the same bytes.

## Contents

Schema `slipgates-feedback.v1`, the PWA's, with `platform: "Windows"`. In order:

| Item | What | Bound |
|---|---|---|
| versions | app, channel, OS, architecture, protocol, host versions | short strings, 20 hosts |
| agents | agents detected, with versions | 20 |
| config | allow-listed settings only (`FeedbackBundleSource.ConfigAllowList`), values redacted; the rest are counted, never named | 100 chars a value |
| journal | the activity log from 60 s before the report to 10 s after (Eng ruling m266), each line masked with the public rules (m242: typed placeholders such as `<path>`, `<user>`, `<email>`, `<url>`, `<ip>`, `<id>`; a secret becomes `[redacted]`). A log entry (a timed line and the untimed lines AppLog continued it on) that names a credential anywhere is masked in place, its continuation lines with it, as one `<line masked: sensitive>` line, and so is the entry after it (a bare value can be logged as its own entry); other entries are kept and masked line by line. This is decided over the whole log before the window and the line cap are cut, and a masked entry's last state is masked too. The report time (`createdAt`) is when the person asked to report, and the window is read around it; the gather does not wait for the 10 s after, and `logWindow` records the window's `from` and its actual `to` (the gathering time if that came first). If masking fails, nothing is sent (`RedactionFailed`) | the newest 200 lines of 400 chars |
| lastState | the newest "UI hang: the last UI state" line in the log, masked the same way, or `none recorded` | 400 chars |
| crashes | recent crash records as closed fields only (Eng ruling m266): the time in UTC, each exception's type and HRESULT (a type outside `System.`, `Microsoft.`, `Windows.` and `AgentBridge.` becomes `<type masked>`) and up to 20 frames in the app's own code as type and method (a name that mentions a credential becomes `<frame masked>`); messages, paths, other frames and any other text are never sent | 5 records, 10 types and 20 frames of 256 chars each |
| logWindow | the log window's `from` (60 s before the report time) and actual `to`, in UTC | 2 timestamps |
| additionalDiagnostics | whether the person chose "Include additional diagnostic data" for this report (the consent record; never remembered) | true or false |
| diagnostics | the app's [diagnostics journal](protocol/v1-diagnostics.md) (#737), newest first: each record exactly as `JournalCodec` writes it (kind, outcome, code, duration, version, our own exception types and frames; no text). A record with a name or string the sender's checks would refuse, or one naming this machine or user, is left out and counted in `omitted`, with any the journal kept beyond what was read. Written compact, so the whole item is within its bound | 200 records, 64 KiB |
| note | the tester's text, with secrets replaced by `[redacted]` | 1000 chars |
| screenshot | optional PNG, base64 | 1 MiB |
| sessionTurns | optional, off by default, one session the person names | 20 turns of 2000 chars |
| additionalLog | optional, off by default: "Include additional diagnostic data" (Eng ruling m266). The activity log before the report (no 60 s floor; up to 10 s after), masked and left out entry by entry exactly as `journal`; if masking fails, nothing is sent | the newest 2000 lines of 400 chars, and at most 256 KB as written in the bundle |
| werRecords | optional, with additionalLog (Eng ruling m21: WER records). Windows Error Reporting records of Slipgates' own programs (AgentBridge.exe and the agent-bridge-host family), newest first, as closed fields: the UTC time, the event type, the program, and the version, timestamp, fault module, exception code/offset and hang signature fields when each is a plain token (otherwise `<value masked>`); a module, assembly or exception type name is kept only when it is Slipgates' own or on a fixed list of Windows and .NET names. Paths, loaded modules, command lines, UI text and every other key are never read; "unavailable" when no report folder could be read, or when a report of ours could not be read and none could; when some could and some could not, the readable ones are listed followed by the notice "Some Windows error reports could not be read; this list is partial." and the item's summary says "Partial" | at most 10 records of 8000 chars; reports past 512 KB are skipped |
| eventLog | optional, with additionalLog (Eng ruling m21: event-log entries from our source; m33 order: after WER). Application event-log entries (Application Error 1000, Application Hang 1002, .NET Runtime 1026) about Slipgates' own programs, newest first, as closed fields: the UTC time, the provider, the event id, the program, and the version, timestamp, fault module, exception code/offset, runtime versions and exception type when each is a plain token (otherwise `<value masked>`); a module or exception type name is kept only when it is Slipgates' own or on the same fixed list. Paths, process and report ids, the exception message, the stack, the computer and the user are never read; an entry about another program becomes `<event masked>` and one that cannot be parsed `<entry masked>`; "unavailable" when the log could not be read | at most 10 entries of 8000 chars, from the 200 newest matching; entries past 64 KB are skipped |
| updateLog | optional, with additionalLog (Eng ruling m266: recent update state lines). The newest whole lines of Velopack's log for the app (`%LOCALAPPDATA%\velopack\velopack_AgentBridgeApp.log`: its update and apply steps), each path first masked whole (one in double quotes to its quote, any other to the end of its line, since a folder name can hold spaces and apostrophes), then masked and left out entry by entry as `journal` (an entry is a `[component:pid] [HH:mm:ss]` line and the lines after it) over all that was read before the newest are kept; when the read starts inside the file, the first entry is masked, and the one after it too when the first line continues an unread entry; if masking fails, nothing is sent; "unavailable" when there is no log | the newest 200 lines of 400 chars, read from the last 256 KB, and at most 64 KB as written in the bundle |
| hostLog | optional, with additionalLog (Eng ruling m266: recent host state lines). This machine's host log (`<profile>\logs\host.log`) reduced to its state lines (`HostStateLines`): each line's time and a fixed label (serving, signed in or not, connected and the reconnect count, connection ended with its minutes and close code, connection failed with the exception's type name, taken over, restarting or stopping and whether the app or the relay asked, stopped, hook intake on or off, and the local API off). The host logs accounts, device and machine names, ids and addresses as free text, so nothing else of a line is kept and every other line is dropped | the newest 200 state lines, read from the last 256 KB, and at most 64 KB as written in the bundle |

The whole bundle is capped at 2 MiB and gathering at 10 s. A source that cannot be read
becomes `"unavailable"`; the error is never recorded, since it could carry content.
Normal feedback's random 16-byte bundle ID is regenerated if its base64url text
happens to match the shared credential scan, so whole-bundle validation does not
depend on chance. Eight rejected candidates fail gathering explicitly. The sender
still validates the ID structurally and excludes it from its text scans.

## Redaction

`FeedbackRedactor` replaces tokens (GitHub, AWS, Slack, `sk-`), JWTs, `Bearer` values, private key blocks,
credentials in URLs, whole `Authorization` values, quoted or bare values of keys named like a secret (also inside escaped JSON), `--token`/`--password` style flags, email addresses, the profile folder name in any `C:\Users\...`, `/home/...` or `/Users/...` path, this machine's user and computer names, and long base64 or hex runs. It only removes; it does not
promise to catch every secret, which is why the person sees the exact bytes first. Nothing here is logged.


`FeedbackRedactor.ContainsSecret` and `BundleHasSecret` use the same credential patterns, so the sender's last check before upload cannot disagree with the redactor. `BundleHasSecret` also joins each JSON name with its string, number or boolean value (also inside nested objects and arrays), so `{"password":"hunter2"}` and `{"token":true}` are caught. Every text is checked twice: as written, and with escapes decoded repeatedly (up to 4 passes). A credential visible only in the decoded form, or escapes still left after the cap, replaces the whole text with `[redacted: escaped secret]`. A bare word such as `token hunter2` is prose and is not treated as a credential. A source that fails or ignores cancellation is cut off at the 10 s bound; a failing session source refuses with `SessionUnavailable`.

## Sending (Windows)
`FeedbackSender` implements `IFeedbackSender`: it re-scans the bundle with the same redactor (JSON values decoded, so `{"password":"..."}` is caught; a leftover email or profile path is refused too; malformed JSON and any scan error are refused) as `BadRequest`, with no network request, seals `CanonicalBytes` into this envelope using the bundle id, requests a `feedback-put` slot and uploads the sealed bytes. The whole send is bounded by 60 seconds; a timeout that is not the caller cancelling is `Unreachable`.

| Outcome | Result |
| --- | --- |
| Uploaded | `Sent(now)` |
| No connection | `Failed(Offline, WhenOnline)` |
| 429 / relay `rate-limited` | `Failed(RateLimited, AfterDelay, 1 min)` |
| relay `quota` | `Failed(Quota, AfterDelay, 1 h)` |
| 500 / 502 / 503 / 504 / 408 / timeout | `Failed(Unreachable, Now)` |
| Relay or storage refuses | `Failed(UploadRejected, Never)` |
| No recipient key | `Failed(KeyUnavailable, Never)` |
| Caller cancels | `Failed(Cancelled, Now)` |

Ordinary feedback has no offline queue and writes nothing to disk. The window keeps the note and the reviewed preview in memory for a manual Try again (the bundle is sealed again with a fresh key) and clears them on close. Failure results carry no report content. Automatic recovery alone uses the bounded [crash custody store](design/crash-reports.md#opt-in-and-automatic-send), preserving exact structured bytes and bundle identity until proven acceptance; uncertain uploads are retained without automatic replay.

## Review step (Windows)
Settings and the tray open the same review/send dialog. It says "encrypted on this device, processed automatically", offers a note and an optional PNG screenshot (1 MiB), and keeps "What's included" collapsed until expanded. The expanded view shows the bundle rows and the exact redacted text. The separate session-turns checkbox names the selected session and starts off; without a selected session it is disabled. Send is disabled while gathering. Sending holds edits; Failed shows its message and manual Try again when permitted (with the retry time when delayed), Sent shows confirmation, and TooLarge or Refused shows why nothing was sent. Close cancels outstanding work and clears the in-memory note, preview and screenshot. Every interactive control has an automation id and accessible name.

`FeedbackReviewViewModel` drives the review before sending. It gathers through `IFeedbackBundleSource` and hands each bundle to `FeedbackSendViewModel.Ready`; `Rows` has one entry per bundle item (label, summary, optional), and `RowsExpanded` starts collapsed. Session turns are a separate option, off by default, named after the session. Changing the note, the screenshot or that option gathers again with a new `FeedbackRequest`, cancels the earlier gather, and drops any gather that finishes after a newer request or after Close. A refusal (`FeedbackRefusalReason`) or a failed gather shows through the send view model (`TooLarge` for `BundleTooLarge`, `Refused` for the rest, `Failed` for an error). Ordinary feedback is not sent until `SendAsync` is called; a recovery review calls it once itself when its structured bundle is ready, and its Close leaves that upload running.

## Sources and availability (Windows)

`AppFeedbackSources` reads what the bundle holds: the window of `app.log` (with `app.log.1` before it) around the report by each entry's timestamp, a line still being written left out, and the newest last-state line, the last five records of `crash.log` (newest first, stack lines kept, for the gatherer to reduce to closed fields), the app's settings scalars, the app's diagnostics journal (`diagnostics-journal.jsonl` for the default profile, `diagnostics-journal.<profile>.jsonl` for another, through `IDiagnosticsJournalReader`), the host's agent report, a session's `session.history`, and (for additional diagnostic data) the end of Velopack's log and of the host log. Reads are read-only and share the files with the running app; a missing, locked or malformed file leaves that part empty. An unknown session reads as not found; a host that cannot answer reads as unavailable.

`FeedbackSenderFactory.Availability` says whether sending is possible: `Available`, `UploadOff`, `NoRecipientKey`, `NoRelay` or `RelayNotAccepting`. The feedback key id and public key are compiled in (`FeedbackSenderFactory.ProductionKeyId` and `ProductionPublicKey`), and `ProductionCustodyVerified` is `true` by the owner's Dec 14 ruling for the beta ([custody](feedback-custody.md)), so a default install sends with them. The app settings `feedbackKeyId` and `feedbackPublicKey` override them for staging, only when both are set; `feedbackUpload` turns feedback off. When unavailable the dialog hides the review controls and Send button and shows "Sending feedback isn't available right now", with Close only; the recovery dialog instead names the reason (`RecoveryOffer.Notice`). There is no plaintext or email fallback.
