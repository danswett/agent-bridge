# The Windows app (P3 core)

The first shippable desktop app: a WinUI 3 window over this machine's Slipgates host, the
host's installer and manager, and toasts that take answers. It is a client of the host,
never the host itself (design §3.2): closing the app never stops a session's bridge, and
everything the app does goes through the same protocol ops and the same host code as the
phone.

When a Windows host offers `sessions.window.show`, Details has **Show window**.
The tray also lists its sessions, including hidden consoles, while the app window is
closed. Each action goes to that session's own machine; it shows the console there,
not inside the app. A tray notification or inline status reports refusals and partial
foreground activation. Disconnected or stale sessions cannot be shown.
Session consoles start at a fixed 160 columns by 50 rows, clamped to the display's largest console window, so hidden launches do not trip Copilot's under-80-column reply Narrow check.

When a host offers `sessions.input.clear`, a Copilot session's Details has **Clear input box**
([#6806](https://github.com/danswett/agent-bridge/issues/6806)), the PWA's action with the same words
([#7484](https://github.com/danswett/agent-bridge/issues/7484)). It frees a lane parked on stale or someone's typing:
words that may be a person's are cleared only after the owner confirms their count, and the lane's next
look (within 2 s) unparks and delivers the queue.

**Queued messages** ([#4891](https://github.com/danswett/agent-bridge/issues/4891)):
each visible Sessions row requests one queue snapshot and shows a count badge only
when the host reports an available queue with a positive count. A row first shown
before its remote snapshot is confirmed waits for confirmation; a visible row gets
one fresh read after reconnecting, while hidden rows wait until shown. **Queue** appears
beside Details and Tools in the inspector, or as a session tab in narrower windows.
Opening it or changing its selected session reads `session.get` with `include: "queue"`
again; no queue polling or push subscription is added. Ordinary session updates
do not erase the separately fetched snapshot. Disconnection, a replaced connection
or a failed read clears it; missing queue metadata means an older, unsupported host,
not an empty queue.

The read-only view lists the unverified sender display, queued time in the viewer's
local zone, age at snapshot, priority, UTF-8 byte size and first-line preview.
**Copy text (preview only)** copies only that preview, never full message text.
An omitted-entries note accompanies a truncated snapshot. This is the host's pending
lane, not the terminal queue or proof of delivery. Newer hosts can recover durable
pending entries; this view does not show durability or fetch full text.
Deliver-now, promote and discard await host operations; backlog colours await
[#4877](https://github.com/danswett/agent-bridge/issues/4877)'s thresholds.

```
 AgentBridge.exe (WinUI 3, unpackaged)          agent-bridge-host.exe serve
 ┌──────────────────────────────┐   local pipe  ┌───────────────────────────┐
 │ Sessions · Usage · Settings  │◄─────────────►│ SessionService (as relay) │
 │ toasts (own COM activator)   │  v1 ops/events│ HostControl (host.* only) │──► relay (optional)
 │ tray · Velopack updates      │  + host.*     │ delivery via injector     │
 └──────────────────────────────┘               └───────────────────────────┘
        │ registers / runs                              ▲
        ▼                                               │ at logon
 Task Scheduler: "AgentBridgeHost_<profile>_<user>" ── agent-bridge-hostw.exe (no window)
```

A **Get started** list above Settings' **Agents on this machine** section (`#384` slice 1, `SetupGuide` in App.Core) orders what a
first-time person does: start the bridge, install a CLI, connect its hooks, sign in to the CLI
(always "Yours to check": opening sign-in is not proof of access), verify selected agents, and optional phone sign-in.
`SetupReadinessReducer` / `SettingsViewModel.CanFinishSetup` require ALL selected agents' current-host
correlated launch/discovery/provider/hook tests, each less than ten minutes old. A historical hook,
installed CLI or another agent's success cannot complete setup. Missing, running, stale, canceled,
blocked, failed and offline checks remain incomplete; unselected checks are not successes.
Until the guided shell supplies explicit `SetupChoices`, detected installed agents are selected.
The reducer persists no success; callers must refresh host status and re-evaluate before Finish.
Local-only means relay/phone are not selected or verified. Selecting either keeps Finish blocked
until the separate remote-verification slice supplies round-trip proof; sign-in alone never counts.
The guide adds no host operation. Slice 2: the installed app (not the demo or a
development copy) opens on Settings once per profile, the first time the host reports agents and none
has its hooks connected (`AppPreferences.GuidePending`, `SettingsViewModel.GuideWanted`). It applies
only to a first install (no settings file existed, so upgraders never see it) and only to a launch that
shows the window: a start at sign-in or a toast launch leaves it pending for the next one.

## Queue rail badge

Each attached, on-screen Sessions row in a visible list requests one bounded
`session.get(include="queue")` snapshot. Its accessible count badge and row name
show only a positive, available, current count; unsupported, unavailable, empty,
stale or detached snapshots never claim zero. Rows wait for confirmation and read
once after reconnecting, while hidden rows wait until shown. Ordinary updates and
clock ticks do not refetch a current snapshot; there is no timer or queue subscription.
The snapshot stays separate from the subscribed session record. The read-only Queue
inspector/tab above uses that same snapshot; delivery actions are not present
([queued-messages issue](https://github.com/danswett/agent-bridge/issues/4891)).

## Local crash evidence

The existing `AppLog` always writes redacted diagnostics to `Paths.AppData`'s `app.log`,
rolling to `app.log.1` after 1 MB. Transcript text is not diagnostic input. `CrashLog`
keeps exception types and frames, not messages or source paths, in `crash.log` and the
existing diagnostics journal. Neither submits anything. Each exception's type is followed by its HResult
(a number, never its message), because a native XAML failure carries no managed frames.
A UI-thread exception is written there first; then, outside self-tests, the app keeps running (the
exception is marked handled and `app.log` says so), unless more than three arrive within 10 seconds,
when it ends as before. A handled exception still leaves its evidence in the run marker.
The marker and `crash.log` include nested/aggregate exception types and frames,
bounded to 16 exceptions and 8192 characters total; no exception messages are retained.
Each profile keeps owned `runs/<profile>/run-marker.<id>.json` records under `Paths.AppData`
(the demo uses `runs/demo`). A per-record lifetime file lease spans Windows sessions;
startup captures only the latest abandoned run in `RunMarker.Previous`, never a running
copy's evidence. All abandoned records are reclaimed only after the new marker and
the selected run's strict recovery report are durable; failed report storage preserves the markers.
Recovery leases span selection, replacement and cleanup. Cleanup failures are returned
as `RecoveryWarnings` and written to `app.log`; the new marker stays owned and usable.
Empty/corrupt records count as unclean. Marker writes flush a
same-directory temporary file before atomically replacing the old marker; failed writes
preserve the old marker and remove the temporary file. Only an actual exit,
not hiding to the tray, calls `Complete()`, including tray Quit and a successful update
handoff immediately before exit. Crash evidence survives closing, with successful shutdown
recorded separately so a survived cycle does not reset healthy layout. A teardown
crash restores the marker and reset eligibility. Self-tests leave markers alone.

**A hung UI thread leaves a minidump (the hang watchdog, #2869).** In the real app (not a self-test or the demo) `UiHangWatchdog` runs a
background thread that posts a no-op to the UI dispatcher every 3 seconds. A no-op unanswered for more than 15 seconds means the UI thread is
blocked (the owner's app once froze with its list still scrolling and left nothing behind), and `WindowsMiniDump` writes ONE minidump for that
freeze, from the watchdog's own thread, which the blocked one cannot do: `MiniDumpNormal`, thread stacks and the module list only, no heap, so far
less of what the app was handling than a full dump (a stack can still hold the value of a local). The UI thread answering again ends the freeze,
says so in `app.log` and re-arms the watchdog: the next freeze is dumped too, and a freeze that goes on is dumped once. Everything the watchdog does, the beats
and the dump, runs on its own background thread: the UI thread only ever runs the no-op. A pause of more than 9 seconds between beats, and Windows' own resume
notice (`ResumeNotifier`, a system callback with no window, so it works while the UI thread is blocked), discard the ping in flight and give the UI a full window
again, and a debugger attached never dumps. A disk with less than 1 GB free gets no dump, and `app.log` says why. A separate log line records the UI's **last state** even when
the dump is skipped or fails, as of the last ping it answered: the open popup children, the focused element and every element holding a pointer capture, by type and `x:Name` only
(never text, content, titles or values; a name that is not a plain identifier is not shown). Popup and capture lists show at most eight elements, with omitted counts.
Capture holders are searched for in the window's and the open popups' visual trees, since a holder is often neither focused nor a popup root (a pane divider
being dragged); the search stops after 4,096 elements (or 64 holders) and then says how many it searched, so an incomplete answer never reads as "none".
The ping reads it on the UI thread, the only one that may touch the XAML, and a reader that fails never stops the answer. A throwing logger never
escapes a beat, and a dispatcher that refuses the ping (an app that is closing) stops the watchdog rather than count as a hang. Dumps are `%LOCALAPPDATA%\AgentBridge\dumps\AgentBridge-hang-yyyyMMdd-HHmmss-<pid>.dmp`,
the newest three kept, and `app.log` names the path or says plainly that the dump was not written. A dump stays on the machine: nothing uploads it, and
the watchdog never touches the host. Before attempting a dump, it records the UI thread's managed id,
the detection time, stalled duration and most recent 40 diagnostic log lines in the owned run marker,
once per freeze. The in-memory log snapshot is redacted before bounding each line to 2048 characters;
it needs no disk read and never waits on the disk log's write lock. Failed disk logging still leaves
the memory snapshot available. A failed marker write is logged by exception type and does not prevent
the dump. These diagnostic lines and dumps remain local, excluded from feedback. If the run then ends uncleanly, the next start's
recovery report includes the hang time and duration even if no dump could be written.

The Core recovery-feedback component can build and validate a strict structured-only
bundle from an in-memory previous-run snapshot, then use the existing encrypted sender.
It excludes diagnostic text, names, machine/session identifiers, notes, images and turns.
New crash markers retain the outer exception's typed HResult for the structured preview
and encrypted report. Legacy markers without that field report null; diagnostic text
is never parsed to recover an HResult.
After an unclean previous run, the real app offers the existing feedback dialog once
the window is ready and brought to the foreground (a background start stays hidden).
It waits while the configured sender's relay is not ready or another popup is open;
if the dialog cannot open, the offer stays pending for the next ready foreground check.
The recovery review starts expanded and shows the exact structured report; optional
notes, screenshots and session turns are hidden. With an available sender the report is
sent once as soon as it is gathered, with no Send button (#6741); closing the dialog lets
that upload finish. Settings > This app > **Send crash reports automatically** (on by default,
#742) turns this off: the dialog then shows the report and a Send button, nothing goes until
Send is pressed, and closing it unsent discards that report so it is not offered again. Proven-unsent failures wait for a later foreground launch; uncertain
uploads are retained without automatic replay. A clean run can offer retained pending
custody, except on the start after an update ended the app (a newer version, the app's own update
hand-over, a run marked by the update hook or closing for another profile's update, whether the
update then succeeded or failed): no dialog then, and a later start offers it.
Demo and self-test runs do not offer recovery. The existing recipient-key, upload setting and
accepting-relay checks remain: when unavailable, the notice says the report was not sent and
why (no feedback key issued yet, upload off in Settings, or service unreachable) and offers
Close only, without collecting other feedback sources.
Raw diagnostic text and machine/session identifiers remain excluded; production feedback
recipient provisioning remains separate work.
Ordinary feedback is available only with a configured recipient and accepting relay, and sends only after the person reviews the redacted bundle and presses Send.

## Decisions

Settings' **Reply box** group offers **Return key in replies**: **New line** (the
unchanged default, Ctrl+Enter sends) or **Send** (Enter sends, Shift+Enter makes a
new line, Ctrl+Enter still sends). The choice is local to this device/profile and
applies immediately, including the Send tooltip and accessible description.
Enter during IME composition is left to the text control and never sends a reply.

The last selected session and conversation scroll anchor are saved on change in the
profile's `*-reading.json` beside the other app stores. Startup restores that selection
and reading position; a missing or stale session falls back to the first available session.
The record contains only opaque session/turn keys and scroll geometry, not transcript text.
This recovery is independent of crash reporting and sends nothing.
The corrections that follow a conversation layout pass (restoring the reading position, keeping the anchor,
following the pinned end) are skipped once 60 of them have moved the view within a second. Passes that correct
nothing do not count, so ordinary streaming (up to about 95 passes a second in the CI self-test) never trips it,
and `app.log` records the first skipped correction of a storm with its count (#3842). The guard keeps at most 60 stamps however dense the burst, and a skipped
pass while a saved reading position, width anchor or pinned end still waits schedules one retry after the window, so a finite burst cannot leave
the correction undone (#3811). They also run once, at low priority,
after the layout event rather than in it, because setting the panel's scroll mode or the scroll offset there starts the next
layout pass; layout that a correction itself causes runs it at most once more in that turn.
Width-change anchoring uses that same deferred pass, not `ChangeView` inside `SizeChanged`,
and follows the end instead of preserving an earlier block while pinned.
A width change blocked by an in-flight scroll correction stays pending until that correction settles.
The native panel stays in `KeepItemsInView`: the app's deferred correction owns end following.
`KeepLastItemInView` can itself cycle with variable-height content
([WinUI issue 11128](https://github.com/microsoft/microsoft-ui-xaml/issues/11128));
switching it during native layout also gives the native panel and the app competing scroll owners (#3782).
Explicit layout in reading-position restores and history corrections catches layout cycles (`0x802B0014`):
WinAppSDK can fail-fast on an exception leaving a `DispatcherQueue` callback even when `UnhandledException`
marks it handled. A cycle in the reading-position restore
drops the restore, including when drawing an older saved turn, and posts end-follow on a fresh dispatcher turn
through the same deferred, storm-guarded path, even after its second pass and without another layout event.
A cycle in history layout stops background drawing until changed history or reader input resumes it,
whether before or after prepending rows, without using unsettled geometry;
if rows were already prepended, the owed correction retries once at low priority, unless navigation takes over.
A second cycle drops the retry. `app.log` records each dropped correction.
If the previous run still ended in a layout cycle, startup sets `<profile>-window.json`, `-reading.json` and
`-panes.json` aside as `*.layout-reset` before loading them and logs the reset, so saved layout cannot crash every start (#3782).
A cycle is either code (`0x802B0014`, or `0x88000FA8` from a queued callback's layout pass), and the run marker keeps
that a cycle was seen even when a later error replaces its recorded crash, so a run that dies afterwards, in another
exception or a CoreMessaging fail-fast, still resets the next start. A run that survived a cycle and then quit cleanly
resets only `<profile>-window.json` at the next start, once: the reading place and pane widths stay (#8724, #8779).
A cycle never moves, resizes or restores the window during the run: that fallback
resized a maximised window from a queued callback, re-laying out a long conversation where a second cycle fail-fasts (#7529).
The first three cycles of a run also ask, from one low-priority callback, for the whole window to be measured and arranged again: a
cycle abandons its layout pass, and a window resized in it could keep drawing only its earlier top-left part (#7529); never more, so a cycle that recurs cannot keep handing the guard new passes to fail in. A cycle within two seconds of one of those relayouts may mean it did not settle the layout: relayouts hold for 30 seconds, and `app.log` says so once per hold. Timing alone does not prove the relayout caused that cycle, so the hold never lasts the run; after it, a cycle gets a relayout again, still within the run's limit.
An exception leaving any other `DispatcherQueue` callback ends the process the same way, as `0xC000027B` in
`CoreMessagingXP.dll` ([WinUI issue 8940](https://github.com/microsoft/microsoft-ui-xaml/issues/8940)), and a cycle
anywhere in the window can throw from any explicit `UpdateLayout`. So await continuations and `async void` failures
posted through the UI thread's synchronization context, host and peer events the app posts to its UI thread, and every
callback the app queues itself (`TryEnqueueGuarded`) and every timer tick (`UiCallbacks.Ticks`, `TimerTicks`) run inside
`UiCallbackGuard`; a source test keeps raw `TryEnqueue` and unguarded ticks out of the app (the owner's desktop P0, Dec 14: a host
leaving while the reply box had focus raised a cycle in an unguarded callback, which ended the app though
`App.UnhandledException` had handled it). The two quit paths stay unguarded, so a quit that fails midway still ends the
process. The guard writes each exception to `crash.log` and survives at most three
in ten seconds, counted apart from `App.UnhandledException`'s allowance; past that, or in the self-test, the exception
leaves the callback as before. `app.log` says `UI callback exception survived` with the type and HRESULT only, and a
survived layout cycle gets the same queued relayout as one `App.UnhandledException` sees.

Flowing labels and button rows measure children only during measure, never during
arrange. Wrapped text can desire less width than it was offered; measuring it again
at that narrower arranged width can invalidate its parent's measure on every pass
and produce a layout cycle (#3782). A real width change still remeasures wrapped
children, while arrange places their already-measured sizes.

Scrolling upward releases the conversation's end pin and resumes drawing undrawn cached
turns even while the pointer remains over the conversation. Older drawing still waits for
the latest exchange's first frame and pauses during active navigation or scrolling.

Sent person-message bubbles recognise host-staged attachment references, including earlier
turns. Images available on a local disk show thumbnails that open a named image viewer;
missing, oversized and non-image attachments keep filename chips without exposing paths.
No remote paths are probed. An image this app sent shows its kept copy
when the file is on another machine: on a delivered reply the app saves each bound image (the
result's `attachments[{id, ref}]`) as a PNG at most 240 px on its longer side, re-encoded without
metadata, under the app data folder's `sent-thumbnails`, named by a hash of the reference; at most
200 are kept, for 30 days. Opening one says it is a smaller copy. Otherwise, if the host offers
`sessions.attach.thumbnail`, the app asks it (`session.attachment.thumbnail`) once per reference per
run, at most 2 at once per host, showing a progress ring in the box; a checked PNG or JPEG joins the
cache and fills the box, while a host without the file says "No longer on the host". Chips for what is not an image
here, and a fixed box for each image (240x160 alone, 114x114 in a grid), are drawn with the
message's words; pictures fill those boxes after the bubble is loaded, never in `Loaded` itself,
an image that cannot be read keeps its box, and a bubble unloaded and loaded again keeps its drawing. Rebuilding it in `Loaded` changed rows' heights inside the layout tick, the likely
reason a virtualised history never settled (`0x802B0014`, #7529). Preview reads are limited to 32 MiB
and 16 million pixels.

### Local API: a named pipe owned by the host

Settings > **Project folders > Add folder...** opens this machine's folder picker. Review the
full path, optional label and exact-folder scope, then choose **Approve folder** (Cancel is
the default). Paths over 1024 characters or containing hidden or line-changing characters
cannot be shown safely and are not offered for approval. Only this person's local Windows
app calls the existing `host.workspace.add`;
there is no terminal step, relay approval or config writer in the app. A disconnected,
read-only or older host cannot offer approval. Refusals are shown without claiming success.
If the host rejects the folder details, replace the optional label with a simple name.
Replies from an earlier host run cannot restore restart guidance after a restart.
After a saved approval, reload launch choices: the host applies the approval to the next
launch without a restart (an older host that answers `restartRequired` still asks for
**Restart** under **Host on this machine**). Approval does not restart existing sessions.
CLI folder trust, hook trust, permissions and remote trust-answering remain separate,
person-owned decisions. Listing/removing folders and subfolder scope are not added here.

Settings uses `SettingsViewModel.ApproveWorkspaceAsync`, not the standalone
`AddFolderViewModel`. That model clears its pending confirmation without sending a
request if the host stops offering folder approval; it adds no Settings UI wiring.

Settings' **Agents on this machine** section uses the host's shared readiness report
(`#384` foundation, partial `#231`), with executable/version detection, hook ownership/intake
evidence and separately labelled current-run hook activity. **Check agents again** requests
a fresh host scan. CLI sign-in, trust and new-session activation stay explicitly unverified;
this is not yet the first-run installer. Each row offers one verb for its hooks' state (#678),
from the host's `hookSetup` (`notSetUp`, `incomplete`, `completed`, `unknown`; App.Core reads it
through one adapter, `HookSetups`, which reads a missing field as `unknown`): **Set up** while
they aren't set up (`notSetUp`, or this profile's intake off), **Repair** only for `incomplete`, a
setup that failed after the host saved its record, across fresh checks, and none when nothing
needs doing: set up (`completed`) but not yet tested by a new session, which the host can't do
yet, says "Not tested yet" (#705) until the host has handled one of its hooks, then "Ready" (#1221; a row with failed hooks, an unknown setup or an older host keeps its own words). Removing Copilot CLI's connection can leave its
owned record when other entries share the file, which the host reads as a setup that didn't
finish; that row keeps its removal and offers **Set up** through a fresh check. Agency runs on
Copilot CLI's hooks (the host sets them up as Copilot's), so what a setup or removal on either row
left counts for both rows; the row that ran it keeps its words.

**An agent installed after the bridge (#231, slice 1).** A card at the top of Settings, "*Agent*
*version* is installed · Set it up to see its sessions in Slipgates", with **Set up** and **Not
now**, and a grey dot (no count) on the rail's Settings item, named "Settings, new agent found"
(the Agents item the spec names doesn't exist on today's one-page Settings). It comes from the host's
typed evidence alone, never its Detail text: the CLI installed, `hookSetup` `notSetUp`, and a
version read, for Copilot CLI, Claude Code and Codex (Agency shares Copilot CLI's hooks and has no
card). It is never offered on a read-only host or beside agent-ha-bridge, never a toast, a push or a
count, and not Needs you. While it shows it holds the agent's only Set up (the row draws none), and
its **Set up** runs the row's own confirmation and `SetUpAgentAsync`, so there is one writer. **Not
now**, or removing the agent's connection, hides the card and the dot for that agent at that version
(`AgentOffersDismissed` in the app's preferences, by agent id, so it survives restarts); a different
version is offered again, and the row's Set up returns. An agent whose version couldn't be read
gets no card, and its row keeps its Set up: nothing invents a version. The card never takes focus,
is raised once as a polite live region while Settings is open, and after Not now focus goes to
the next card or to **Check agents again**.

A row the app can't act on has its own words and no verb, in the neutral secondary text with no
status colour, never Ready, Not set up or Needs repair, and nothing on it is a button that can't
work (Creative's rulings on #784 and #705):
- hooks the host holds back (`blocked`: a read-only host, or another profile's) say
  "Read-only · *why*" ("this machine's bridge is older", "another bridge profile owns its
  hooks", or "set in this bridge's settings"), and Install CLI is hidden on them;
- hooks the host reports `failed` with `hookSetup: unknown`, which its setup refuses, say "Hook
  ownership couldn't be checked · *why*" ("access denied", "file in use" or "couldn't read"), or
  "Hook intake couldn't be checked · *why*" for this profile's intake record;
- `unknown` beside any other hooks comes only from a host older than the field, and says
  "Can't check · this machine's bridge is older". Its rows offer no Set up, Repair or Remove: the
  detail's words they once fell back on offered actions the host might refuse.

Each reason is said once, on the status line: a Version or Hooks line beneath it that would give
the same reason says only the fact ("Hooks: Not checked").

No row shows an exception's, a command's or an installer's own text, which named paths: each
says why from a known set (`AgentWords`), and the app's log keeps the host's words. That
includes a setup's outcome: "Set up · restart the bridge, then start a new session to check it",
"Repaired · …", "Removed · sessions already running keep their hooks until they end", or
"Setup failed · *why*" ("Repair failed", "Removal failed"), and the CLI's line: "Not installed"
with **Install CLI** where the host installs it, else "Not installed · install it on this
machine" with no verb; "Installing…" while it runs, **Install CLI** showing its ring (a plain button,
never a toggle, with its item status "Installing…", still focusable and its presses ignored, ui.md
§9.1 A4) and **Cancel** beside it ("Cancel CLI installation"); then the
state the check finds, or "Install failed · *why*" (for example "Windows Package Manager couldn't
install it") with **Install CLI** offered again. **Remove connection** comes after the verb, in
Danger text, never an accent button, and is shown only when the host says this profile has a
setup to remove (`completed` or `incomplete`; the host refuses a removal without one). Both ask for
confirmation naming the agent (Cancel is the default) and use the host's owned hook backend. The
buttons are named for the product they act on ("Set up Copilot CLI", "Remove Copilot CLI's connection"; sessions, pushes and banners name the agent instead), with
AutomationIds of their own (`SetUpAgent_<id>`, `RemoveAgent_<id>`). A setup's progress ("Setting
up…", "Repairing…", "Removing…") and result stay on its own row (`AgentStatus_<id>`), a polite
live region named for its agent ("Copilot CLI: Setting up…") and raised again as each is drawn,
once per status: a raise for a status the row has moved on from is skipped. A failure is in Danger. Successful changes refresh
readiness evidence, and restart remains a separate person's action. No CLI sign-in, hook trust or workspace approval is implied.
With messaging on, Copilot/Agency setup explicitly asks to register the packaged `slipgates`
MCP server in the shared user-wide config, including cross-workspace read scope. Claude/Codex Set up/Repair asks the same consent for their user configs. Healthy
non-migrated rows (also migrated Codex) retain **Set up MCP**, a separate Claude/Codex button, for explicit repair independently of hook readiness. A prior config is backed up before changes;
structured results show the config/backup paths and any legacy-name migration, including
partial setup failures after registration. Turning messaging on asks for the same consent;
turning it off removes only an owned Copilot entry. Updates refresh existing consent only. Removing a connection removes only owned Copilot MCP registration; Claude/Codex entries stay.
MCP opt-in requires `host.agents.setup.mcp` for Copilot/Agency and `host.agents.setup.mcp.multi-agent` for Claude/Codex.
**Sign in / Switch account** separately confirms opening the supported CLI's own browser/
terminal login flow. It preserves the same agent home and Claude configuration mode as
future sessions; the refreshed child PATH also includes newly installed runtimes.
Complete or cancel in that terminal. Credentials stay with the CLI, and opening or closing
its window never marks account access, entitlement, hooks or trust verified. Older CLI
versions without a documented standalone login command require an update or direct login.
Agency sign-in remains organization-managed. Bridge relay sign-in is separate.
Older hosts explain that an update
and restart are needed, and disconnected hosts show no stale agent rows. See
[agent readiness evidence](protocol/local-pipe.md#agent-readiness-evidence) for the contract.
Version commands are contained in Windows process jobs; non-Windows hosts keep installation
and ownership detection but explicitly report version probing unavailable for now.
Home Assistant setup, configuration and verification are outside the first-run design
while its model is redesigned (#384); existing integrations are unchanged.

**Install CLI** is a separate, cancel-default confirmation for missing Copilot, Claude and
Codex executables. It uses Windows Package Manager's community `winget` source with fixed
IDs `GitHub.Copilot`, `Anthropic.ClaudeCode` and `OpenAI.Codex`, keeping package hash checks
and Windows policy intact. Consent covers source/package agreements and required runtimes:
Copilot may need PowerShell, and Codex may need ripgrep and the Visual C++ runtime.
User scope applies to the selected CLI, **not necessarily its dependencies**; required
runtimes can request Windows administrator approval. No existing CLI is upgraded,
no package manager is silently bootstrapped, and no credentials, hooks, folder trust or
permission bypasses are configured. Agency remains organization-managed.
Missing App Installer or an explicitly configured executable gets actionable feedback.
Progress belongs to the host and is recovered by new Settings windows and after reconnect.
A lost reply leaves cancellation visible instead of implying the installer stopped.
The host contains WinGet in a process job, confirms cleanup before another install, and
cancels and awaits active installation cleanup before shutdown or replacement. Unconfirmed
cleanup blocks further installs in that host and requires checking Windows installation
activity before restarting. Cancellation cannot promise rollback of external installers,
and Windows deployment services outside the job may already have changed the machine.
The host refreshes executable discovery
before reporting installation and Settings rechecks readiness even after incomplete work.
This is not yet a complete first-run wizard or a clean-machine qualification.

* **Same protocol as the relay channel.** The pipe carries the v1 messages exactly as a
  Noise channel does (`{id, op, data}`, `{re, ok, result|error}`, `{ev, seq, data}`), so
  `SessionService` serves both through one interface (`IProtocolChannel`). Answers,
  replies, attachments, stops and usage behave identically from the app and the phone.
  `push.*` is the one exception: Web Push is for devices through the relay, and the app
  has its own toasts.
* **Framing:** a 4-byte little-endian length, then that many bytes of UTF-8 JSON, at most
  the size of one Noise transport message. Details in
  [protocol/local-pipe.md](protocol/local-pipe.md).
* **No Noise locally.** The pipe never leaves the machine (its ACL denies network logons),
  and both ends are checked by the OS: only the current user can open it, and the host
  checks the connecting process's user and elevation. Anything that could read or forge
  pipe traffic already runs as this user, and could read the device key (DPAPI) and the
  transcripts directly, so encryption would add key management and no protection.
* **Who may connect:** the pipe's DACL grants the current user only and denies `NETWORK`;
  the first instance is created with `FILE_FLAG_FIRST_PIPE_INSTANCE`, so a pipe someone
  else created first under the name makes the host fail loudly rather than share it; the
  client talks only to a pipe served by its own user; the host refuses a client process of
  another user, or an unelevated one when the host is elevated (a medium-integrity app
  must not drive an elevated host). The same user elevated is served (#9085). macOS and Linux use a Unix socket in the profile folder,
  which is `0700`.
* **Host management ops are local-only** (`host.status`, `host.subscribe`, `host.signIn`,
  `host.settings`, `host.restart`, `host.stop`): the relay path never dispatches them.
* **Only the app manages the host.** The host traces each connection's process and its
  ancestors. One that is, or runs inside, an agent session (a live session's process, one the
  host launched, or any agent CLI) may read sessions and nothing else; the app is
  `AgentBridge.exe` (the app) beside the host, started from anywhere but an agent session. Anything
  else of the user's keeps the sessions ops but not management. A host that refuses the app's
  stop or restart is left running, never ended, and the install, update and uninstall hooks do
  nothing to the host from inside an agent session. A safety rail against an agent restarting
  its own host, not a security boundary
  ([local-pipe.md](protocol/local-pipe.md#who-may-manage-the-host)).

### Other machines: through the relay, as a device of the app's own

The app shows every machine on the account, as the PWA does
(`pwa/js/fleet.js`): this machine's sessions over its pipe, and each other machine's over a
Noise channel through the relay, carrying the same v1 ops. Answers, replies, End session,
usage and toasts work on another machine's cards exactly as on this one's, each going to that
card's own host. A reply's file over 256 KiB, up to 100 MiB, goes to another machine through
the relay's blob store as the PWA's do (sessions.attach.blob, [blobs.md](protocol/blobs.md)):
sealed here with a key of its own, uploaded straight to storage, and fetched, opened and
checked by that machine's host; the key travels only inside the channel. Where the machine or
the relay does not offer it, files go up to 256 KiB, and an image is shrunk to fit.

* **Its own device, the host's account.** The app connects to the relay with a P-256 key of
  its own (kind `app`), kept like the host's (in the TPM, or with DPAPI) in
  `%LOCALAPPDATA%\AgentBridge\app\device\<profile>`. It never uses the host's key, so the
  relay sees two devices, and the host's own connection is never replaced. For the account it
  asks this machine's host (`host.relay.account`, [local-pipe.md](protocol/local-pipe.md)),
  which hands it to the app alone, like every management op, so there is no second sign-in, and
  the token only ever goes to the relay that issued it. It asks again when the host signs in
  to another account, and after the relay refuses it.
* **One copy per person.** The relay keeps one connection per device key, and the
  single-instance lock is per Windows session, so the same person signed in twice runs the
  app twice with one key. Only the copy holding `relay.lock` (in the key's folder, open for
  the app's lifetime) connects; the other shows no other machines and says where they are, and
  takes over when the first copy ends. The key is loaded or created under a second, brief lock
  (`init.lock`), so two first starts at once make one key, not two. If the relay still replaces the app's connection
  (`4009`), the app does not reconnect on its own, as the host does not: it waits until this
  machine's host signs in again or comes back, so two copies never evict each other in a loop.
* **Which machines.** Every host in the relay's presence for the account, other than this
  machine's own (its device id is the `machine.id` its hello gives), which the app reaches over
  its pipe. Each gets a connection that subscribes to sessions and usage and reconnects as the
  pipe's does. A host that refuses this device is not a lost connection (#602): an error in reply
  to hello, or to the subscribe after a hello that offered nothing to read (no `sessions.read`, as
  a host that has not approved this device answers). It changes only at that machine, so the app
  logs it once, not at every attempt, and asks again after 5 minutes (`Fleet.RefusedRetryDelay`),
  or sooner when the account's machines change, that machine comes back online or it is opened,
  though never sooner than the ordinary 5 s. Any other failure is retried every 5 s, as before.
  Of a host that offers `sessions.patch`, either connection asks for each change as only what
  changed, and, reconnecting to the same run of that host with a list it held whole, for only the
  sessions changed since and the ids of the live ones
  ([v1-sessions.md](protocol/v1-sessions.md#patches-sessionpatch), #601). A patch it can't apply,
  or a resumed snapshot that can't be whole, asks for the full snapshot, as a gap does.
  Session writes posted to the UI are applied only while their channel is still followed,
  checked when the post runs, not when it was queued (#547). A replaced channel cannot
  restore or remove a session, refuse the current list, or change its discovery hold.
  A discovery change updates a pending snapshot end only on that snapshot's channel.
  A machine that leaves presence while the app's relay connection stays up on the
  same account stays (#269): its rows, the session open, its tab, your order and pins are kept,
  each row saying "Offline · last seen …", and its connection goes on trying. Nothing on those rows
  can be answered, approved, replied to, attached to, ended or launched on, and their questions
  are not in Needs you, the badges or toasts (a question toast it raised is withdrawn, and raised
  again quietly if still asked once it is back). Its rows are acted on again only once the
  snapshot after it returns has confirmed them: rows that ended meanwhile go then, and a question
  that ended never becomes answerable. Every answer, reply and End session passes one gate
  (`Deliveries.Hold`, set by `Machine`), so a toast's button is held too. It goes, with its cards
  and toasts (answer outcomes too), once forgotten or after 15 minutes offline (`Fleet.OfflineKeep`,
  as the PWA), and stays listed with the offline machines. While the app's relay connection is down,
  every machine stays as it was and reconnects when it is back. With no account to find them
  through (this machine's host signed out, or refused), they all go, and so do the last account's
  when the host signs in to another account or relay, without waiting for the new one to connect. The
  app serves nothing on the relay: it only opens channels, as the PWA does.
* **Offline machines.** The account's hosts that are not connected, from the relay's roster
  ([roster.md](protocol/roster.md)), are listed at the foot of the Machines page with when each was last seen,
  never this machine's own. **Forget** takes two presses, the first arming for 5 seconds; the
  app is a person's device (kind `app`), so the relay accepts it, for a machine that is not
  connected. One that comes back leaves the list, its arm with it. A relay without a roster
  lists none.
* **Not the app's management.** Another machine's host is never managed from here: `host.*`
  is the pipe's alone, and a relay channel answers it with `unknown op`.
* **On screen.** With more than one machine, machine tabs over the list show every machine or one
  of them (those that don't fit under "N more", never scrolled sideways, #290), and each row names its machine on line 2. Usage merges every machine's
  readings into one row per allowance, the freshest reading of each, as the PWA's does, asks
  each host for the readings it keeps from the account's other machines (`usage.shared`), and
  keeps the last reading of each allowance between runs in `<profile>-usage.json`, so a reading
  outlives its machine going offline; a row's age says `read on <machine>` in its tooltip and
  accessible description unless this machine read it (#172), not on the line, where the account
  is shown whole instead, and the summary names each allowance's account (#225). A toast for
  another machine's question says which machine, and its answer goes there.
* **Needs you** (#165, [ui.md](design/ui.md) §6.1). The list pane's first section, above the rows (#180), every pending question on
  every machine, whatever the machine tabs show, oldest first: the session's title, the question's
  first line (an approval's whole prompt, when it fits), the machine and agent, how long it has
  waited, and a delegate's name when a delegate asks. Approve once and Deny press the card's
  own buttons (its `QuestionViewModel`), offered only for Copilot's prompts, which a host writes
  whole and literal, and only under the whole prompt (600 characters and 12 lines at most, no
  table, code wrapped, shaped as a host writes it: prose, then at most one fenced block ending
  it, its fence naming no language but json or diff, no link, whose words hide where it goes, and no
  character drawn other than where it runs, such as a bidi control, a zero-width space, a
  variation selector, a right-to-left letter or a blank-looking space (U+00A0, U+2800, #546); a hidden character
  the entry's line shows as an escape like `\u202E`) since Approve once allows all of it; a
  longer approval, a Codex one, a
  form and anything this app can't answer open the session in the session pane, its row selected; a prompt marked
  `answerAtMachine` says so, with no controls. The lane never moves a row. Its count is the
  tray's "Slipgates · N need you" and the Sessions badge.

### Starting the host at logon: a scheduled task

Per §3.1 and §3.2, a per-user scheduled task with a logon trigger, `InteractiveToken`
and `LeastPrivilege`, so the host runs unelevated in the person's interactive session,
where delivery can reach their consoles (§6.2). A task rather than a `Run` key because it
never stops the host on battery or after 72 hours, and does not depend on Explorer's startup
list. Non-admin users can register a task for themselves; nothing here needs elevation.

* Name: `AgentBridgeHost_<profile>_<hash of the user SID>` (G3: never `AgentBridgeDaemon*`,
  which agent-ha-bridge and the G5 probe use).
* Action: `agent-bridge-hostw.exe serve --profile <profile>`, a tiny `WinExe` beside the
  host that starts `agent-bridge-host.exe` with no console window and waits for it, so no
  console flashes at logon. The host itself stays a console program for the CLI.
* A host that crashes is started again by the launcher, not by Task Scheduler: the task's
  restart-on-failure acts only when the task fails to launch, never when its process exits
  with an error, so a crash used to leave the machine without a host until the next sign-in
  (#106). The launcher starts it again after 3 s, 6 s and 12 s (each under the app's 60 s
  start timeout, so a Start pressed meanwhile gets that host), then gives up and says so in
  the host's log, which the app shows. A host that ran 10 minutes before crashing has its
  attempts back. Only a crash counts, by exit code: an unhandled exception (0xE0434352) or
  another NTSTATUS error or exception code (off Windows, a fatal signal such as SIGABRT),
  including one on the way out of a `host.restart`. Under the launcher, `host.restart` ends
  the host with code 75 once it has fully stopped, and the launcher starts the replacement at
  once and keeps watching it. Everything stopped on purpose ends with a small code and is never
  started again: 0 for a stop from the app, `host.stop`, an update or an uninstall; 2,
  3 (another host has the profile) and 4 (refused); -1 when the app ends a host that would
  not stop; 1 from Task Manager; 0xC000013A for Ctrl+C or logging off. A Stop from the app
  also covers the launcher, which no pipe reaches between crash restarts or while the host it
  restarted is still starting: Stop writes a marker (`host.stopped` in the profile's folder)
  that the launcher checks after every host exit and every wait before starting the host again.
  It is written just before the host is asked to stop (or when no host answers). Ordinary
  Stop and Restart first wait for the host's usage probes; installs, including local Restart to
  update, skip that app-side wait only with verified installation ownership (#6482).
  A host that crashes during a probe wait, or while the app quits during it,
  is still started again; the Stop then says the host ended unexpectedly
  rather than that nothing was stopped, but only when its process has gone and nothing answers
  on its pipe (a host whose process is still there but no longer answers is reported as not
  stopped). Stops run one at a
  time (Settings' Stop and Restart, an update's), so a second waits for the first and finds the
  host stopped, rather than clearing the first's marker (#238). The app then
  waits until the task's run has ended, stopping a host that opens its pipe meanwhile; and ends
  the run itself if it is still there after the 60 s start timeout, then waits up to the stop
  timeout for the launcher and its host to be gone, so a Start or Restart after it never takes a
  host on its way out for one that runs. The host is created in the launcher's kill-on-close job
  object (`PROC_THREAD_ATTRIBUTE_JOB_LIST`, never added afterwards), so it ends with the
  launcher however the launcher ends (Task Scheduler's Stop, the app ending it, a crash): a host
  still starting never runs on unwatched, believing a launcher will restart it (#420). The job
  allows silent breakaway, so what the host starts (agent sessions) is not in it and runs on.
  The serving launcher also records itself (`launcher.pid`: its pid and start time) in the
  profile's folder, held open so no second launcher can write over it and deleted as its handle
  closes, however it ends; an app opened after it started, with no logon task, finds it to wait
  for or end, and a process since given its pid is told apart by its start time. A `shadow run`
  launcher neither records itself nor touches the marker. The app writes the marker, and a
  launcher looks at an earlier one's time and clears it, each under `host.stopped.lock` beside
  it (held open with no sharing, so a process that ends lets it go, and the empty file left
  blocks nothing): unlocked, a Stop's new marker written between a launcher's look and its
  delete was deleted, and the host started after Stop had said it was stopped (#478). A
  launcher that cannot have the lock within 2 s leaves the marker; an app that cannot writes
  it anyway, says so in its log, and waits for the lock once more to write it again if it has
  gone meanwhile. An app opened after a launcher started waits for the host that launcher
  brings up, but starts one fresh launcher if it ends first with no host answering (it saw a
  Stop, or its host ended on purpose). The app starts a launcher only under that lock, looking
  for a marker first and starting nothing if one is there, so another process's Stop either
  comes first or writes its marker once the launcher exists, which keeps it; without the lock
  within 2 s it starts nothing and says so in its log. It runs the logon task the same way,
  though the launcher that run starts comes later, by Task Scheduler, so a Stop from another
  process just after the run can still be cleared by it as older. The app runs one Start or
  Stop at a time: a Stop cancels a Start that is under way or waiting before
  it writes its marker, so the Start pressed at launch never starts a launcher after a Stop
  pressed meanwhile, and a Start asked for after a Stop runs once that Stop is done (#478). The
  Start at launch waits for the sign-in setup off the UI thread, but counts as asked for at
  launch: a Stop that finished meanwhile cancels it too (#7703 P25). A
  launcher looks for the marker again
  before every start of the host, once its record is held, so a Stop that came just after it
  cleared the last one is honoured even when the app could not find it yet.   Every host the launcher
    starts looks for the marker itself once its pipe is open and exits without serving if it is
    there (#986), whether or not the launcher holds its record; a host the launcher cannot vouch
    for (one it could not create in its job, or one started while it could not hold its record)
    also hands that look on to the replacement it starts after `host.restart`. A Stop that fails otherwise (timed out, cancelled) before the host answered it,
  with the host or its launcher still there, clears the marker too, each looked for on its own and
  within the stop timeout; once the host may have accepted the stop the marker stays (#986). A host that refuses the app's
  connection (one of them elevated) is a refused Stop: left running, with its launcher, and the
  marker cleared. Without the task, a Start while a launcher the app (or an earlier run of it)
  started is between crash restarts waits for its host rather than starting a second launcher.
  Every start clears the marker (the app's Start; a launcher starting, at sign-in or through
  the task, clears one written before it started, while a Stop since, by an app that could not
  yet find it, stands). A host that looks for the marker once its pipe is open and finds it
  exits 0 without serving; it looks before it restores what a reboot or a crash took, and a
  restore it starts resumes no agent until that look has passed (#986).
* A call to the host over the local pipe is answered by its answer, not by a late failure of its own write (#2558). A host that answers
  and hangs up at once (Stop answers, then exits) can have the app read the answer and the end of the stream, and close its end, while the
  app's own write of the request is still completing; that write then fails with "Cannot access a closed pipe" although the host served the
  request. The request's answer, when it is already in, is the outcome. A request with no answer in still fails with the write's failure
  (`LocalChannel.RequestOrderedAsync`).
  On the host's end (#4134), the action a client asked for and the host accepted (Stop, Restart, a remote restart's Leave: a `ChannelReply` marked
  `RunsIfUnsent`) runs once the request is accepted, whether or not the answer reached the client: a client that reads the answer and hangs up
  at once, or is gone before it is sent, no longer leaves a host that said "stopping" running. The send failure is logged
  (`local pipe: the reply to host.stop could not be sent ... its action runs anyway`); a follow-up that is not such an action (a subscribe's
  snapshot) still needs its answer on the wire first. Stop's lease on deliveries is therefore not given back when its answer fails.
* The app starts the host through the task when it is registered (so it runs the same way
  at logon and on demand), and directly otherwise.
* The task allows one instance at a time (`IgnoreNew`), and its instance is the launcher, which
  outlives the host it waits for by a moment. Task Scheduler drops a run asked for meanwhile
  without a word, so a start right after a stop (Restart, an update that failed to apply, the
  app quitting during one) runs the task only once its last instance has ended, waiting up to
  the 60 s start timeout for that, and then gives the host it starts the start timeout of its
  own (#280). A host that instance is still bringing up counts as started.

### Updates: Velopack, one version for app and host

**Session survival boundary** ([restart-survival issue](https://github.com/danswett/agent-bridge/issues/5314)):
the app's planned `HostManager.StopAsync` uses the host pipe, then may end its
recorded launcher PID and profile logon task after a bounded wait. Fake-process
tests pin those requests and targets, not the OS effects on job descendants.
The existing Windows session-job release test pins breakaway permission and
absence of kill-on-close; it is a real-process test, not a fake restart proof.
A fresh `SessionSource.StartAsync` discovers live sessions before returning.
Fake Copilot, Claude and Codex process bindings reappear with the same session
and fleet node ids; incomplete discovery retains already discovered rows, but
a new host does not blindly restore remembered roster rows.

`PackageProcesses.Others` only refuses conflicting package profiles; it does
not select processes to terminate. Agent images/arguments inside `current`
do not make them another profile. `PackageHandoff` passes package/root arguments
to external `Update.exe` through `InPlaceHandoff`; these tests cannot establish
the external updater's termination scope or explain an incident.
The [message-delivery contract](message-delivery.md#busy-sends-to-claude-let-claude-code-queue-part-of-2568-proposed-owner-decision-pending)
also distinguishes recovered durable lane payloads (fresh authority required)
from memory-only busy-Claude receipts, watches and slots. Forgetting the latter
does not prove loss of a prompt already held by Claude; no replay is authorized.
These fake-only pins are not installed-host/update qualification.

The Velopack package holds the app, the host, its launcher, the injector and the agents'
hook (`agent-bridge-host-hook`, docs/host-hooks.md), published
into one folder with one version. An app update is a host update, so they skew mostly when an
update did not finish: the app restarted onto the new release while the host kept running the old one (or
the reverse). The app restarts its own host onto files already installed once the machine is quiet
(the host restart, below); any other skew is said, not repaired by itself (the version-skew banner,
under Ready, below).

The host updater contract (`IHostUpdates` and `UpdateRelease`) lives in
`AgentBridge.Host.Core.Updates`, independent of the HA adapter. The existing HA update
controls consume that same contract; this extraction does not disable or remove them.

* Pack id `AgentBridgeApp`, installed in `%LOCALAPPDATA%\AgentBridgeApp`. Not
  `%LOCALAPPDATA%\AgentBridge`: that is the host's data root (device keys, accounts,
  config, logs), and Velopack deletes its install folder on uninstall.
  Install and update hooks add the stable `current` directory to the per-user PATH,
  so `agent-bridge-host` works in a new terminal without admin rights. Reinstalling
  does not duplicate it; the default installed app also checks it on startup to
  repair older installs. Uninstall removes only that installation's entries.
  Other PATH entries and expandable values are preserved. Windows is notified
  after a change; already-open terminals may retain their inherited PATH.
  Portable copies never register PATH. Once the install root holds every command
  `current` served (`agent-bridge-host.exe` and slot migration's `agent-bridge-hostw.exe`),
  the entry moves in place from `current` to the root (#6842); until then it stays.
  Agent-session lifecycle refusals apply, and registration failures are logged.
* `OnBeforeUpdateFastCallback` (the old version, before files are replaced) stops the host
  over the pipe and waits for its process to exit, so nothing in `current\` is locked. Every
  update the app starts has stopped the host already, but local Restart to update can skip
  the app-side usage-probe waits. The hook finds it stopped and begins nothing. One it finds running (an update the app did
  not start) is stopped only if its usage probes are done within 6 s. Velopack gives this hook
  15 s and kills it after that, carrying on with the update
  ([Velopack: App Hooks](https://docs.velopack.io/integrating/hooks)), so the hook waits at most
  10 s in all and leaves the rest to the app's own start and exit. If the probes are not done, the
  host is not asked to stop at all, and Velopack ends it with the package, which can cut a Codex
  app-server it started mid-refresh (#238). The app turns off Velopack's own apply of a downloaded
  update when the app starts (`SetAutoApplyOnStartup(false)`), so an update is applied only by
  the app's own install (with the probe-wait exception below), or by a person: `Update.exe` run by hand,
  a newer setup run over the app, or an uninstall. If one of those comes while a Codex usage probe
  is running (up to about 10 minutes for one that is slow to answer, usually under a minute) and
  Codex happens to be refreshing its sign-in, the person may have to sign in to Codex again.
  Keeping the probe alive across those is #974. The same holds for uninstall, whose hook has
  30 s, and which then goes on.
  `OnAfterUpdateFastCallback` only registers PATH, never starts the host (#497, #1167).
  It used to start the host through its
  logon task and wait up to 10 s for it, but Velopack 1.2.161 ends every process in the package
  as soon as a hook exits (`run_hook` in its `windows/util.rs`), so that host never survived.
  Observed in Velopack's own log on one machine (`velopack_AgentBridgeApp.log`, 49 updates), that
  hook took 4–15 s: 38 finished in 4.3–14.5 s, and 11 ran into its 15 s limit and were killed.
  A host it started then ended at once matches the double start #497 reports after an update.
  Every update here
  restarts the app, from Restart to update or from the host's own update, and the restarted app
  starts the host once.
  The app also stops the host itself before it hands an update to `Update.exe`, and starts it on
  launch if it is not running.
* `OnBeforeUninstallFastCallback` stops the host and attempts bounded cleanup of only the
  default profile's owned agent hooks and instruction blocks, using its saved agent homes.
  It never uninstalls a CLI, signs out an account or takes over migrated/unowned hooks.
  Failure is logged and recovery data remains; reinstall and use Settings to repair.
  Private hook binaries/runtime and profile data are retained for existing sessions.
  Velopack runs this hook from `root\current`, which slot activation does not refresh, so on an
  activated install it is the version from before activation that runs it (#8416).
* Setup run over an existing install (#8416): Velopack 1.2.161 ends every process under the root,
  moves the root aside and extracts a fresh legacy one (`current`, its root `AgentBridge.exe`
  stub), so `slots\`, the slot pointer and settings, the bootstrap ledger and the root
  `agent-bridge-hostw.exe` alias are all gone. `OnAfterInstallFastCallback` registers PATH and then
  registers each profile's enabled logon task that runs from this root again, onto
  `current`, so the hosts start at the next sign-in. Disabled tasks and another copy's are left as
  they are. Velopack starts the app (unless silent), and the app starts the host.
* Feed: GitHub Releases of `danswett/agent-bridge` (pre-releases included unless turned
  off; every merge to main publishes one, below), or a folder or URL holding
  `releases.<channel>.json` (`releases.win.json` for x64, `releases.win-arm64.json` for Arm64) in
  `%LOCALAPPDATA%\AgentBridge\app\feed.txt` (for testing on a VM).
  If a GitHub release download returns HTTP 618 (`jwt:expired`), the app's downloader renews
  that same asset once with a cache-busting query, including after Velopack's lowercase fallback,
  without selecting another release or digest.
  The existing bounded download fallback remains; persistent failures stay failures. HTTP 403/429
  and non-project URLs get no renewal. Velopack's checksum and the app's DownloadMark/handoff
  checks still reject tampered bytes before readiness or activation.
* Update phase boundaries are journaled in the profile's app preferences before reporting
  to the host, independently of pipe availability; progress ticks do not rewrite the journal.
  Atomic replacement keeps the previous complete preferences file during a write. After
  app-process loss, unfinished work becomes a durable failed outcome (an unfinished device
  press remains refused), with its phase and release, and the reporter retries it on reconnect.
  Saved phases never restore live progress or authorize an old install press. An actual
  install's startup announcement takes precedence and clears the phase journal.
* **Release discovery** (#530, `ReleaseDiscovery` in `AgentBridge.Host.Core/Updates`). The only
  request that counts against GitHub's API limit is the release list
  (`api.github.com/repos/danswett/agent-bridge/releases`), and it is made unauthenticated: 60 an
  hour for the whole IP address, shared with everything else behind it. The app's GitHub
  sign-in is the relay's and is never sent to the API, and the updater borrows no other
  credential. Each release's `releases.<channel>.json` and the packages come from their browser
  download URLs, which the limit doesn't count. Velopack's `GithubSource` asked for the list at
  every check, from every profile's app and host and at every press of Check, and so ran the
  budget out. Now the app and every host on a machine share one answer, in
  `%LOCALAPPDATA%\AgentBridge\app\release-discovery.json`, with a lock file beside it so they
  take turns: GitHub is asked at most once every 10 minutes (plus up to 2 minutes of jitter)
  whoever asks, and checks in between are answered from the file. After that the request
  carries the ETag (`If-None-Match`), and a 304 is answered from the file; GitHub doesn't count
  a 304 against the limit only for authenticated requests, so the interval is what bounds an
  unauthenticated budget. A 403 or 429 is not asked again until `Retry-After`, or
  `X-RateLimit-Reset` once `X-RateLimit-Remaining` is 0 (at least a minute and at most an hour,
  plus up to a minute of jitter). Any other failure (no network, a 5xx, an answer that isn't a
  list of release objects, or one with a field the updater can't read, such as
  `[{"prerelease":{}}]`) is backed off from a minute, doubling up to an hour, and such an answer
  is never kept. A backoff in force
  is said even when a clock put back makes the last list look fresh again. Until then a check fails at once, with
  no request, saying when it will next try and when the last good check was. Those times are
  carried as instants (`ReleaseDiscoveryException.RetryAt`, `LastSuccess`) and said in the local
  time of the process that shows them. Settings shows that
  as the update status rather than as an error, and a failure is never reported as "up to date".
  A TLS failure identifies the GitHub release-list phase and retains its inner error for the
  failing call. Only the fixed TLS reason and existing retry deadline survive restart, not
  certificate or exception text; a retry never disables certificate validation.
  What the account's other devices are told the app last checked (`UpdateState.CheckedAt`) is
  when GitHub last answered, not when the shared copy was read.
  No static feed is published (no Pages copy of `releases.<channel>.json`, and every release is a
  pre-release, so `releases/latest/download` finds nothing), so the API list stays the source.
* **The release list from the CDN first** (#927, on since the relay went live). Only the list is
  rate limited, so SRE's relay at `releases.slipgates.com` caches just that response for every
  machine. `ReleaseDiscovery.ReadCdnFirst` is on (a constant a release flips, never a setting), so
  discovery asks
  `https://releases.slipgates.com/repos/danswett/agent-bridge/releases?per_page=10&page=1` (the same
  page and size as GitHub's request, pinned in code) before GitHub, whenever its shared copy is
  due again, and GitHub only when the relay's answer isn't used (a 502 from the relay, which is
  how it answers when it has no copy and GitHub fails, a body that isn't a list, no `Age`, and
  so on). `feed.txt` always wins over both. The relay is untrusted transport, so its list is used only
  if it answers 200 itself (no redirect is followed), within 10 seconds, and the list:
  * is one GitHub could have given (the same checks as GitHub's), with no draft and every
    release tagged `v<version>`;
  * names every asset's download under
    `https://github.com/danswett/agent-bridge/releases/download/<that release's tag>/<asset name>`
    (and its API `url`, if any, under this repository's release assets), with nothing else in the
    URL: a checksum only proves a package matches the feed that names it, so a list naming
    another host's feed could name a hostile package;
  * has something to install on this machine (a release carrying its channel's
    `releases.<channel>.json`): an empty list, one cut short or one with nothing for this channel
    is a failed read, never "nothing newer";
  * offers this channel nothing older than GitHub's last list here offered it, nor than the
    version installed. That is judged by the newest release carrying this channel's index (with
    pre-releases only when they are on), which is what Velopack offers from it, never by the
    newest tag anywhere in the list: a forged newer release with only another channel's index
    must not pass while Velopack takes an older one. Only GitHub's own lists set that floor, so a
    relay's list can't make later ones look old;
  * says how old its copy is (`Age`, which the relay must send, `0` for a fresh fetch) and that
    is at most an hour: a copy of unknown age is not used.

  A relay's list kept in the shared file is judged again, the same way, for each check that
  would be answered from it (its channel, pre-release choice, floor and installed version may
  differ from the check that fetched it), and by its age then (`Age` at fetch plus the time
  since), so a copy taken just under the hour isn't served past it; one that fails for that
  check sends it to GitHub unless GitHub is held. During that hold, rejecting the kept copy
  still permits a fresh CDN read under the normal source/grace checks. GitHub's persisted Retry-After still binds:
  no early GitHub request, no extension from reading the hold, and a failed fresh CDN read
  retains that deadline for the next background check. Restarts retain the same deadline.

  Feeds and packages still download from those GitHub URLs and are still checked against their
  checksums as before (#719). A list from the relay counts as old as the relay says (`FetchedAt`
  is when its copy was made, so `UpdateState.CheckedAt` and Settings say that), and it doesn't
  end GitHub's backoff: only GitHub answering does, and if the relay then fails, the check is
  held until GitHub's time as before. Which answered is kept with the list (`Source`, `cdn` or
  `github`) and said in the app's and the host's logs at each ask, with the relay copy's age or
  the plain reason it wasn't used, never an exception's text.

  **A person's press reads the CDN first, fresh** (owner decision, Nov 22; extends #2225). This slice
  wires the Home Assistant press and Settings' **Check for updates**.
  Settings passes `pressed: true` through `ObservedUpdater` to `VelopackUpdater`, which marks
  that async release check as pressed. Parameterless checks remain background checks, including
  after a failed press; `SettingsUpdatePressTests.cs` covers both successful and failed presses.
  Both ask the relay before GitHub and bypass the kept list on that path:
  `ReleaseDiscovery.PressCdnOldest` (five minutes) is the oldest live relay copy it accepts, including
  the fallback after a GitHub refusal, where
  a background check accepts an hour. Its age and kept timestamp include body-read time.
  The list is judged exactly as a background relay list is (above), and a refusal, a stale copy
  or no answer goes on to GitHub as before. A press still asks
  GitHub first once its 6-hour revalidation is due, and the 24-hour relay grace and every other rule
  above are unchanged; a press while GitHub is held re-asks the relay rather than serving a kept copy.
  Eligibility is checked again after the relay answers, so a response cannot bypass due revalidation
  or expired grace. If the GitHub hold expires during that read, the fallback asks GitHub; if the
  hold remains and the fresh read fails, the press reports the hold without asking the relay twice.
  A second relay attempt follows only an intervening GitHub refusal.
  The existing transient-GitHub-failure exception remains: if GitHub can be asked
  but gives no readable answer other than a rate limit, a still-valid kept list may answer
  without extending its freshness or starting a backoff.
  "GitHub is limiting" is said only when no source answered. **Trade-off, accepted by the owner:** a
  compromised or stale relay can withhold an update from a press for as long as GitHub's revalidation
  allows (up to six hours); package authenticity is unaffected, since feeds and packages still come
  from GitHub and are checked against their checksums. Background checks still ask GitHub first when
  its revalidation is due; making them relay-first, with GitHub's revalidation never blocking one, is
  the next slice.

  **An old relay copy may offer a newer release but never says "up to date"** (`ReleaseDiscovery.CdnFreshFor`, 10 minutes, the check
  interval). A copy up to an hour old (`CdnOldest`) is still used, but once it is older than `CdnFreshFor` it counts only if it names a
  release newer than the one installed: an offer meets the halt and digest checks as any does. A copy that shows nothing newer is "unknown",
  because it may predate a publish (a 27-minute-old copy said "up to date" while the next release existed): it is refused like an over-age
  copy, so the check fails with words, GitHub is asked or its backoff says when, and the next check tries again. The copy kept here is judged
  the same way by its true age on every check, and the log says why (`its copy was N minutes old and names nothing newer ...`). The halt
  rules, `CdnOldest` and the 72 hour cap are unchanged. The log's fallback line says GitHub is asked first and the relay is the fallback
  if GitHub refuses, which is what happens.

  **GitHub is revalidated every 6 hours** (`ReleaseDiscovery.GithubRevalidateEvery`). The
  relay says how old its copy is, so a compromised relay could serve an old but valid list with
  `Age: 0` for ever, and the floor above only moves when GitHub answers: machines would be frozen
  on that list and never offered anything newer. So when GitHub last answered a check (a 200, or a
  304 for its list) is kept in the same state file, `release-discovery.json` (`gitHubAnsweredAt`,
  written atomically; one file shared by the app and every profile's host, so a GitHub answer to
  any of them counts for all), and only GitHub's own answer moves it, never the relay's.
  Once it is 6 hours old or missing, GitHub is asked first, obeying the existing backoff and
  Retry-After. Only a 403, 429 or persisted rate-limit hold permits the validated relay during
  a 24-hour window from GitHub's last answer (`GithubRelayAtMost`): bounded extra availability,
  not indefinitely renewable relay trust. With no GitHub answer, one persisted bootstrap starts
  at the first refusal. Relay reads, further refusals and restarts never renew either anchor,
  GitHub's backoff or its version floor. A 500 or network failure still fails as before.
  Future or corrupt anchors fail closed. Only a 200/304 for the pinned GitHub list renews its
  answer time and clears the bootstrap and terminal expiry; another list does not. Logs name
  relay grace and its ending instant. Inside the 6 hours the relay is used as above.

  Observed expiry is saved as `RelayExpired`, so a successfully saved expiry cannot reopen
  after restart or clock rollback, even back inside the ordinary six-hour interval. This
  durability depends on a successful state-file replacement. If saving expiry fails, the
  current process refuses relay grace, but restart plus clock rollback can expose the older
  unexpired file and permit grace again until its original anchor expires. No restart-safe
  expiry guarantee is made when those writes fail.

  **What a compromised relay can still do** (a risk both reviewers of #1175 accepted): choose
  among this repository's genuine releases, whose feeds and packages still come from GitHub and
  are checked against their checksums, and flip a release's pre-release flag, so a machine with
  Include pre-releases off could be offered a genuine pre-release. It cannot offer anything older
  than GitHub's last list here or than the installed version, and it cannot hold a machine on an
  older genuine list beyond normal six-hour revalidation, or the limited 24-hour grace window,
  subject to the clock and persistence qualification above.
* **One channel per architecture** (#222, `build/app-channels.ps1`). x64 is in Velopack's default
  channel, `win`, as every copy installed before Arm64 builds was packed; Arm64 is in
  `win-arm64`. The channel is recorded in the installed package (`current\sq.version`), and
  Velopack's `UpdateManager` reads only that channel's feed when nothing names one, which neither
  the app nor the host does: an x64 copy is never offered an Arm64 package, nor the reverse,
  whichever is newer (`HostUpdatesTests`). Moving x64 to another channel name would strand every
  installed copy on its last version, so it stays `win`.
* **The wrong architecture's build** (#2756, `ArchitectureCheck`). An installed x64 copy on an Arm PC (Windows
  runs it emulated, slower) says so once a version as the interactive app starts, when its window is in front and
  before the recovery offer: "This is the Intel/AMD (x64) build of Slipgates, but this PC is Arm", with **Get the
  Arm installer** (this version's `Slipgates-win-arm64-Setup.exe` from our own release; the releases page for a
  version that is not a release) and **Continue anyway**, the default. Either answer is remembered for that version
  (`architecture-notice.txt`); nothing is stopped or blocked, and the host, updates and headless starts never show it.
  The PC's architecture is read with `IsWow64Process2`; when Windows cannot say, nothing is shown. An Arm copy on
  an Intel/AMD PC never starts (Windows refuses it), so that direction is only in the check's tests.
  The additive offline `agent-bridge-quality app-package-machine --pe FILE` probe reads
  PE/COFF machine metadata; `--package FILE` reads exactly `lib/app/AgentBridge.exe`.
  It reports x64, arm64, x86 or `machine 0xXXXX`, with uppercase hex; exit 1 means
  non-PE or a missing/duplicate app entry, and exit 2 means arguments or input failed.
  It neither loads nor executes code nor validates signatures or release admission.
  Existing PowerShell packaging callers remain unchanged.
* **When updates install by themselves** (#4468): what installs unasked, Install between turns and
  the host's version heal, goes at **any time** by default (owner, Dec 13 10:27 PT: no 02:00-05:00
  window; `installWindowStart` and `installWindowEnd` unset). Settings' **When updates install by
  themselves**, per machine and profile, chooses **Any time** (the default), **Only in the update
  window** (offered as 02:00-05:00 Pacific Time, with its start and end kept in `installWindowStart`
  and `installWindowEnd`; `InstallWindow`, read at the instant from the updater's clock, so daylight
  saving moves it), or **Hold** (`installHold`: nothing unasked at any hour until it is turned off;
  the hours are kept).
  A person's own press (Restart to update, a device's Install) is never limited by any of them. A
  release ready and kept waiting says so in Settings, and when it installs.
  The hour pickers are hidden and disabled for Any time and Hold. Loading or refreshing their hours is not an edit:
  saved equal endpoints remain Any time (or Hold), without rewriting preferences or re-entering the setters.
  Unreadable hours display the whole default pair; merely opening Settings does not repair or save them.
  With an update staged, the updater logs each observed window opening and closing, even under Hold:
  installing, or its deferral reason; the closing line retains the last in-window decision.
  Edges crossed during a check or host stop are logged before the handoff, even if it fails.
  An automatic install's unreadable host status gets three consecutive attempts, with one- then
  two-minute backoffs on existing ticks, logging each attempt and failure without a status-failure "Needs you".
  The update stays staged; outside the window or under Hold its waiting line names the pause.
  Automatic pre-install status probes run only inside the window, even after file waits; the next occurrence grants a fresh
  bound even if sleep skipped the closed hours. An overnight window keeps the same bound across midnight.
  Exhaustion permits the normal overdue reminder and defers further attempts until that opening,
  or for 30 minutes (`CheckEvery`) with **Any time**, whose window never closes.
  A successful read preserves the existing install checks; manual and device presses are unchanged.
* **Updates in the background, installed as "When an update is ready" says** (`AutoUpdater`,
  #516; owner decision on #689, 6674007815; Product, 6674016765 and 6674052423; Creative,
  6674096426): Settings has "Include pre-releases in updates" and "Download updates
  automatically", both per profile (`<profile>-settings.json`) and both on by default. The
  installed app checks on start and every 30 minutes, and downloads a release it finds at once,
  without stopping the host or closing anything. Below them, "Install updates beside running
  sessions" (per installation, person-only; `HostManager.ActivateSlotsAsync` and
  `DeactivateSlotsAsync`, docs/design/update-coordinator.md) installs into a new slot so running
  hosts and headless sessions keep running and move at their next start (from a terminal:
  `& <install root>\agent-bridge-hostw.exe slots on|off|status | Out-Host`; this switch is being
  removed: [#8400](https://github.com/danswett/agent-bridge/issues/8400), owner decision D1, gives every machine
  one layout with no setting, and until it lands the switch works as described here); older slots are deleted at a later start, keeping the active one and the previous one recovery can return to. Then **When an update is ready**, a two-choice
  picker kept per machine and profile (`whenUpdateReady`, unset meaning the default,
  `AppPreferences.DefaultWhenReady`), says what happens:
  * **Restart to update** (*For a machine you use*), the default for a new install and any
    machine not set: it waits, for as long as it takes, for the person's Restart to update:
    **nothing installs because the host is idle, or because it has waited long enough**. Before
    #516 the app installed by itself once the host had been idle for two minutes, or six hours
    after it found the release whatever the sessions were doing, and so exited under the person
    without a word.
  * **Install between turns** (*For a machine agents use*; the owner sets it on dev boxes and VMs
    until a machine role exists, #384): it installs by itself, through the same path as Restart
    to update, with a whole snapshot read in full. An idle snapshot settles for five seconds
    (`SettleFor`), with no two-minute wait: a session going idle sets a tick for then, rather
    than the next minute's.
    **Running turns and pending questions never hold an automatic install** (#6500, #6530):
    with a complete, readable snapshot, it installs at once, including after a prior refusal clears.
    `WaitAtMost` and `ReturnGrace` govern held-update reminders only, never installation.
    Installing stops only the host (`HostManager.StopAndApplyAsync`), not the agent sessions.
    Transcript-backed questions retain their full session/question identities when the host
    rereads the unchanged transcripts, and resume their previous answerability without dismissal.
    Existing hook-only answer-at-machine restrictions are unchanged.
    An unread snapshot still holds admission (the host's link down,
    its sessions not read in full, or one read past a field); after six hours the log and update
    state's `waiting` say "Needs you: …", at most daily in the log.
    An Install pressed on another
    device goes at once in either mode, over turns and questions (#6504, #6496). Changing the setting takes
    effect at once (the app looks again). Setting it from the phone is #801's.
    **At any time, unless a window was chosen** (#4468; owner, Dec 13 10:27 PT: no 02:00-05:00 default): automatic
    updates install at any hour when `AppPreferences.InstallWindowStart`/`End` are both unset. A person who chose the
    update window (02:00-05:00 Pacific Time as offered, read at the moment from the updater's clock, so daylight saving moves
    it) gets installs only inside it; outside it a ready release waits, phase `waiting`, and `waiting` reads "it waits for
    the update window 02:00-05:00 Pacific Time". One time set and the other unset or unreadable is the whole offered pair,
    never a window open all day; with no time zone known a chosen window is closed and says why (any time needs none). A person's press,
    Restart to update, a device's Install or Update now, is never held by the window. The per-machine setting is a later slice.
  * **The host restarted onto its installed files** (#2869; owner decision, 2026-11-23, "Yes, at a quiet
    moment": it changes G2's "banner only" for this one case): an update can leave the app on a new
    release with its own host still running the old one (four test machines ran app 0.1.7845 over hosts on
    0.1.7684, and "Check for updates" said up to date). When the host is older than the app, the host files
    for the app's release are already installed beside it (the version of `current\agent-bridge-host.exe`,
    read at the time, and exactly the app's own release: files newer than the app are not restarted onto), no
    release is waiting to install, the halt policy allows it (a stale policy, or the app's release halted,
    holds it), "Download updates automatically" is on (off, nothing happens unasked), and the machine is
    quiet (no turn running and no question or approval waiting, over a whole snapshot settled for
    `SettleFor`, 5 seconds, as for Install between turns), and inside the update window (#4468, as above), the app asks the
    host to restart (`host.restart`: it ends with code 75 once fully stopped, and the launcher starts the
    replacement from `current\`). **Not an install,** and in either mode: nothing is downloaded, and
    Restart to update is unchanged. Only this machine's own host, over its own pipe, is ever restarted,
    never a remote one. `VersionSkewHeal.Decide` decides (the installed files as the release it needs),
    once for a release: a restart that fails backs off (an hour at most) and is given up on after three; one
    the host answers that leaves it old is not asked again until the app restarts (what is remembered is
    the run's). A skew it does not heal (the files missing or not the app's release, the host newer) is only
    said, in the banner. **Quiet is decided at the moment of the ask,** as for Stop and an install between
    turns: the host then settles its usage probes and holds its delivery gate (up to 15 seconds) before it
    exits, so a delivery or typing in progress is waited for, but a turn or question that begins in that
    window is not looked for again. That is acceptable for the same reason it is for those: the agents'
    consoles are separate processes and keep running, and what the host was carrying (a question or
    approval) is the cost the restart warning already names.
  * **Update now, from another device** (#1159; design in
    [v1-update.md](protocol/v1-update.md#update-now-1159)): the
    person's phone, or this app on another machine, asks for the release ready here to go now,
    accepting about a minute of downtime. The app then skips its two-minute wait, the backstop
    and its own "Restart to update now?" dialog (the phone's confirmation stands in), but nothing
    else: another profile running, a build folder, the probes' hold and the checked package copy
    all apply, and it leaves only through the host's #805 quiet lease, so it never stops the host
    while an answer or reply is being typed. Once durably accepted, turns, questions and approvals never
    hold the update within its consent window, even after a quiet-machine press without a dialog (#6513 in the protocol).
    What was confirmed covers the machine for 15 minutes from its signature; after that the press is kept and installs only at a quiet moment (#6507). A press signed on that device within two minutes, `permissions.remoteManage` on, and
    one restart in six hours of its own, then the two in six hours it shares with a remote restart
    (owner, #1161). While it waits the devices see why as a code (`waitingCode`: a Codex usage
    check, held at most 11 minutes; older hosts may also report session-activity holds), and
    how it ended as one too (`last.code`), which they word themselves; the app's log names the
    device that pressed it and what it went over.
    On this app's Machines page, another machine reporting `installing` with `requestNow`
    reads "Restarting to update…" while connected and for 90 seconds after it leaves, then
    Offline or Connecting as usual. A return clears the grace; forgetting the machine or
    signing out discards it. A plain Install keeps its existing status. The app remembers the
    last 32 Update now requests it signed per machine before sending, so their later outcomes
    use the fixed code wording even if the press's reply was lost and its update row was
    recreated on reconnect.
    The existing Machines-page Install is now **Update now**: one press if quiet, otherwise the existing session/state/warning sheet before signing.
    It sends only `now`, never plain Install. Confirmation takes at most 40 seconds, the whole dispatch (including queued sends) 15, with a shared 55-second click budget even when the host asks for fresh confirmation.
    A deadline cancels queued dispatch; an unconfirmed send may have reached the machine, so feedback says to check its status before trying again. Nothing retries automatically.
    Accepted state lasts until a newer event/connection; without progress, "Update requested." never invents it. Refusals show without retry/bypass; `confirm` shows the host's current busy sessions and requires fresh consent.
    Disabled controls explain absent/unknown reasons; disconnected or presence-offline confirmations leave page feedback until the machine returns. Each new press clears its result announcement, so identical later outcomes announce again; download start/finish/restart announce politely, not every percent.
  * **Ready:** a banner over every page, "Version *v* is ready. Restart to update." with
    **Restart to update** (an `InfoBar` with no close button, like the other app banners, so it
    stays while the release waits), and the same line and button in Settings. No toast: toasts
    are for what waits on the person, and an update can wait (Creative on #719, as #231 ruled for
    a newly found agent). The bar and Settings' update line are polite live regions, each change
    of their words said once (ready, restarting, failed; a release that became ready while
    Settings was busy, once it is idle), and Settings' own download at most every quarter
    (ui.md §9.1 A6). Errors name the next step in one sentence: "The update didn't download.
    *Product* will try again at *time*.", or "The update didn't install because bridge
    profile 'work' host (pid 4242) runs from this installation." Profile blockers name the
    profile and PID (or explicitly say the profile is unknown); other reasons keep their summary kind.
    `Details:` adds the exact refusal when it differs, including paths or exception text. Each local
    Restart to update logs its request and exact refusal/code. A failed install is a
    warning bar whose button reads **Try again**; while restarting, the button shows its progress
    ring, ignores presses, keeps focus and says "Restarting…" to a screen reader, never drawn at
    rest in accent (Creative on #719, 6675195544). There is one restart with one state, whichever
    control starts it: Settings' Restart to update goes through the banner's
    (`SettingsViewModel.ShareRestart`), so the control pressed shows its ring, the banner shows
    "Restarting to update…", and a failure shows on the banner as the warning with Try again,
    never as an error (Engineering's second-family review, 6676638175; Creative, 6676653935). A
    release Settings downloaded itself, with automatic downloads off, is taken by the app's
    updater when Settings' Restart to update is pressed, so the press installs it (6677216492).
    Nothing is said twice on one screen (Creative, 6677102646): while the banner, above Settings,
    offers the release or says why it didn't install, Settings' line doesn't repeat it; with no
    banner, Settings says it, once. A check from Settings that GitHub refuses or limits is
    Settings' own news, said there with its next check as a status, after the offer when Settings
    says the offer, and whatever the banner says; Restart to update stays. A newer release downloaded while
    one waits takes its place. A release an earlier run downloaded is
    ready from the next start, before any check (`UpdateManager.UpdatePendingRestart`), so it is
    offered offline or while the feed refuses (#530), but only if it came from the feed and
    pre-release choice selected now and is still the bytes verified for it
    (`update-downloaded.txt` in the app's data says which, with the checksum).
  * **Version skew** (#2869, #2833; owner, 2026-11-23: banner only, but for the one case in the bullet above): the app and
    its host on different releases is said in this same banner, in the slot Ready has, one banner at a time, over every page
    (`AppUpdateViewModel`, `SkewNote`): a ready release's banner first, since its Restart to update is
    the person's press for this too. With no release ready it is words only, no button: "The bridge host
    is on version *h* and this app on *a*. Restart the host in Settings to bring it to *a*." (the host
    older), or "... Check for updates in Settings to bring the app to *h*." (the app older); Settings' host
    card keeps its own Restart advice. **The banner only shows it:** nothing is installed because of a skew, in
    either mode, and the one thing done unasked is the host restart in the bullet above (the host's files
    for the app's release installed, the machine quiet); every other skew is only shown, and the person's
    press is the only action, Restart to update when a release is ready, or Settings' host Restart.
    What counts as skew is `VersionSkewHeal.Decide` (a version that
    is missing, 0.0.0, a prerelease or not a release number is unknown, never skew); it is said once to a
    screen reader, and goes when the two agree. `AutoUpdater.Versions` is what it reads: the updater's
    installed release and the connected host's.
  * **Older startup files** (#7990): an installation activated on slots by an older release keeps that release's
    root `AgentBridge.exe` and `agent-bridge-hostw.exe`, which can't repair a damaged slot. Ahead of anything else (a
    ready release's offer, or an update that did not install, follows once they are up to date) the banner says "This installation's startup files predate the current updater. Update startup files to bring them
    up to date; your profile and sessions stay as they are." and its button, **Update startup files**, installs the
    current ones from the installed release's verified package (docs/design/update-coordinator.md, D3a). It waits
    for no host to run (Stop the host in Settings) and refuses anything it can't prove, saying "The startup files
    weren't updated because ..." with the one action to take, and Try again.
  * **Every package is checked against its release** (`DownloadMark`, Engineering's
    second-family review of #719, 6676612221): Velopack (1.2.161) takes a package already in its
    folder under the release's file name for the release without checking its bytes, so one
    downloaded from another feed under the same name and version would pass. Before a download, a
    package there that doesn't match the chosen release's checksum from its feed (SHA-256 where the
    feed gives one, else SHA-1) is removed; after it, the package is marked ready only when it
    matches, and otherwise removed and the download has failed. The mark keeps the checksum and its
    algorithm. A package offered after a restart must still match it. **The check reaches the
    installer** (`PackageHandoff`, #984): `Update.exe` opens the package it installs by its path,
    once the app has exited, and the shared packages folder is every profile's, where another
    profile could write its own feed's package of the same version after the app's check (#719,
    6677353697). So just before install the package is copied, from the handle that checked it,
    into this profile's own folder (`<profile>\app-update`, which no other profile's updater
    writes, and which is private to this user as the attachment folder is: a protected DACL
    granting this user alone, nothing inherited, `PrivateFolder`), and the copy is checked against
    the same checksum again from a handle that keeps it open, read-only to everyone else, until
    the app exits. The app then hands the install to a copy of itself (#3343, `InPlaceHandoff`):
    it copies its `current` folder to `<profile>\app-update-helper`, outside the installation,
    where Velopack's rename of `current` and its stop of the installation's processes don't reach,
    starts that copy with `--inplace-apply`, the package copy, its checksum and the app's PID and
    start time, and exits. The app and the helper each ask `LifecycleGuard` first (#67): inside an
    agent session nothing is copied, installed or started (the helper exits 4). The helper waits for
    the app (that PID with that start time, so a reused PID is not mistaken for it), holds the copy
    and checks it again, then runs `Update.exe` as Velopack's `ApplyUpdatesAndRestart` would
    (`--silent apply --rootDir …`), but with `--package` naming the copy, `--norestart`, and silent
    (#1167), so Velopack's own "Installing Update" window
    never shows: the app's Updating screen stands in for it (below); `--packageDir` stays the shared packages folder, where
    `Update.exe` takes its install lock (`packages\.velopack_lock`), so profiles still can't
    install over each other. Only when that apply fails while another process holds a file in
    `current` does the helper install the same checked package in place (`InPlaceApply`), holding
    that lock throughout; a package without its manifest or its app, or naming a link or a path
    outside, is refused first. Either way the helper then starts the app again. **Wait for the
    app** (#1173): the helper does the waiting, so `Update.exe` gets neither `--wait`, whose parent
    is now the helper, nor `--waitPid`, which in Velopack 1.2.161 logs "Access is denied" after a
    successful wait.
    The copy goes at the app's next start. What remains: `Update.exe`
    checks nothing itself when it opens the copy (it takes no checksum), so a process running as
    this same Windows user could still change the copy after the app exits; such a process could as
    well replace `Update.exe` or the app itself. A release whose feed gives no checksum is never installed. The checksum proves the
    package is the one the chosen feed names, not who published it: the feed supplies its own
    checksum. The app downloads full packages only (`AppPackages`): Velopack rebuilds a release
    from deltas into a package that is never the full package's bytes, so it would fail this
    check (6677216492).
  * **Restart to update** says what a restart would interrupt, when a session here is waiting on
    the person or has a turn running ("Restart to update now?", Not now the default): the agents
    keep running, but a question or approval the host was carrying may then have to be answered
    at the machine. It asks last, after any download and every check, just before the host stops,
    so a session that became busy since the press is counted (and a host reconnecting, or refusing
    the app, is warned of too, since it may carry a question the app can't see); Not now leaves the release offered
    and says nothing went wrong. Only that decline (or cancelling its delivery wait) is logged `reason=cancelled`, and it
    ends the press the restart was answering as `cancelled`; a bare `not now` hold logs `reason=interrupted`. A check,
    download or install cancelled from within the app (not an HTTP timeout, still a failure) keeps its press, counts
    no failure and is retried after a minute (`interrupted`). A departed Update now so interrupted before hand-over
    departs again for the same request once quiet (never before a delivery retry): the same live host answers
    `committed`, a restarted one `changed`, which ends it. After Restart to update is chosen, another profile running from
    the installation is looked for again, since the dialog may have stayed open a while. A turn,
    question or session that comes or goes after the person chose Restart to update does not undo
    it or ask again during that install attempt. Persisting the accepted operation and reconciling
    sessions by their full IDs at handover remain tracked in [#6481](https://github.com/danswett/agent-bridge/issues/6481). When the
    sessions were idle and no dialog was shown, a session that becomes busy before the install
    starts still refuses the press. One
    install at a time: a second press (the banner and Settings at once, or a device's Install) is
    refused and leaves the first alone, and a press during a background check waits for it, then
    installs only what is downloaded once it has finished. An install that fails
    starts the host again and keeps the release offered, to be tried again only when the person
    presses again. Then the host is stopped over the pipe, and `Update.exe` started with the
    checked copy and `--background --profile <profile>` (above), whose new version
    starts the host again. The stop has a flushed, atomically replaced, profile-local
    `host.update.json` transaction bound to the Windows user, installation, profile,
    machine and signed-in account when a host is present. The reservation and initial Stop
    marker are captured before reading live identity; an unreadable identity refuses install
    rather than being taken for an absent host. A replacement PID/instance is reidentified through the
    same user-checked profile pipe, with fresh executable/start-time evidence, and held
    and stopped again before another file scan. An unrelated or unidentifiable host,
    changed authority or a later Stop refuses apply. A Stop after the transaction
    is reserved also prevents recovery restart, even while the update is still
    waiting for other profiles before its first host stop. The normal next-app host start
    clears the transaction; it never replays the install or grants an old press authority.
    Ownership reads use the bounded status-pipe recovery too: identity comes from the
    recovered connection's handshake and status, never the disconnected host's handshake.
    Recovery repeats no probe-hold or stop command.
    **What the person sees** (#1167): with the window open (on screen,
    neither hidden in the tray nor minimised) as the install begins, its content becomes one
    centred state while the host stops and `Update.exe` takes over: an indeterminate progress ring,
    "Updating to version *v*" (a heading, which takes keyboard focus so a screen reader reads it,
    and a polite live region should focus not be had) and "*Product*
    closes for a moment and opens again by itself. Your agents keep running.", with no buttons,
    on the page's layer (the window colour in high contrast). While the host's stop waits for
    headless sessions to finish a turn (host.status `updateTurnWait`, #10449), the line starts
    "Waiting up to *h:mm* for *N* sessions to finish a turn.", so a wait of minutes does not
    read as a hang. The rail and the pages under it are
    collapsed meanwhile, out of reach of the pointer, Tab and a screen reader, and search is
    disabled; should the install not go ahead, they come back and focus returns where it was.
    It adds no wait. A window hidden in the tray stays hidden, so an update from another
    device shows nothing on a machine no one is looking at (#1159). The app records, before it
    hands over, the version it is installing and whether the window was open, and once
    `Update.exe` has started, that it did (`updateHandedOver`). The new version's
    first start then opens the window again if it was open and shows "Updated to version *v*." as
    a closable success bar with **What's new** (the release's notes); otherwise a toast says the
    version it came from and the release's notes, as before. **A failed install is never
    silent**: `Update.exe`, silent, shows nothing when it fails and starts the old version again,
    so a start still on the old version after `Update.exe` started shows the update bar as a
    warning, "Couldn't install
    version *v*. *Product* is still on *old*.", with **Try again** while the release is still
    ready, and a toast as well when the window wasn't open; the words come from the versions,
    never an error's text, which goes to the log. A newer release ready, or the next press, clears
    it. Where `Update.exe` never started (the app quit or ended between recording the install and
    handing it over), nothing was attempted: the log says so, the devices see it as not
    installed, and the person is told nothing. The banner's and Settings' take the same path (`AutoUpdater.RestartToUpdateAsync`),
    which refuses while another profile's app or host runs from this installation (below), asking
    the host for its own pid first. The banner offers only a release the updater has ready: while a
    newer one found since is still downloading, or held after a failed download, it offers nothing.
  * **Files held by Windows** (#2345, #2353, [timeout fix](https://github.com/danswett/agent-bridge/issues/2866)):
    before stopping the host, check only locked installation files (any type, including `.pri`)
    with Restart Manager. A completed clear scan serves only the duplicate checks right after the
    wait and as the stop begins (cheap
    file checks invalidate it if the locked-file set changes); the last check before the host stops,
    after any confirmation or departure, always scans again, since an outside process can take an
    image the app already holds without changing which files are locked. A last scan runs after
    the host stops and any applicable probe and other-profile waits, right before the handoff;
    a holder found then is named, the host is started again and the install refused.
    The cheap check opens each file exclusively for an instant, so a lazy assembly load in that
    instant could see a sharing violation; a shared open would miss holders that allow writes.
    Confirmed holders retain the two-minute release wait (checks back off to ten seconds).
    An inconclusive scan (unknown, unreadable or timed out) is retried at most twice per check:
    the first scan has its existing 120-second deadline, retries have five seconds each,
    and retries wait one second. Each retry group is bounded to 132 seconds of scan and retry time,
    using the injected clock. A check begun within the confirmed-holder release wait may finish
    afterwards, by no more than one retry group. Without a confirmed holder after those attempts, log the inconclusive
    result and continue with the normal host stop and install, not a file-holder refusal.
    An inconclusive result invalidates any earlier cached clear scan, so the next gate cannot
    reuse it even when the locked-file set is unchanged. The fresh gates before stop and handoff still run. A previously
    confirmed holder remains blocking until a completed clear scan releases it. A SYSTEM service
    is named even when its image is unreadable; refusals include process/service name and PID,
    never the absolute image path. Verify a confirmed external holder's association with one installation file
    before naming that relative path ([holder diagnostics](https://github.com/danswett/agent-bridge/issues/2858));
    the aggregate registered-file list is not proof of which file a process holds. A holder that
    releases between queries or changes creation time is unknown, never a guessed filename; holders
    already confirmed in the same check stay named beside it.
    Match PID plus creation time throughout. Include non-executable resources such as `.pri`
    files, not only DLLs and executables. A scan timeout names Restart Manager and its deadline, never
    claiming a confirmed holder. Quit and each scan's deadline stop it between Restart Manager
    calls, so it neither bisects further nor names a file (unknown); a call already in flight
    finishes on its own thread, but the deadline gives the scan lock back, so the next scan can
    start while that native call is still finishing (#2866). A scan waits for one in progress only
    until its own deadline, then reports unknown. The first start after an
    update that did not take names holders within the same two-minute budget.
    Waiting carries no Installing credit; a confirmed holder that persists
    keeps the old install intact with recovery text and the existing 10/20/40/60-minute backoff.
    This path never stops a service or self-elevates; it does not replace the later slot design.
  * **Usage probes hold ordinary Stop, Restart and unverified-owner installs** (#238, #6482): before those,
    the app asks the host to hold its
    usage probes (`host.probes.hold`) and waits until no Codex app-server it started to read
    Codex's allowance is still answering or in its grace: cutting an app-server's input mid-refresh
    can sign Codex out, which its custodian guards against when the host goes first (#6729). A host
    that cannot say, or is still busy
    after 11 minutes, is neither stopped nor ended; the stop fails and says why.
    Installs, including local Restart to update, skip these app-side waits and other profiles'
    holds only with verified installation ownership; no owner, missing/stale records or mixed
    verified/unverified hosts retain the live hold and refuse an unreadable one.
    New hosts can skip their shutdown probe drain for a verified install. Older hosts can still drain for 60 + 30
    seconds and exceed the 10-second host-exit timeout, failing before apply and retrying.
    The delivery/typing stop lease and package/file checks remain. A host that refuses the stop
    because a delivery or typing outlasted its fence (90 s for an update's stop, which holds new
    deliveries from its start; 15 s for any other planned stop) is still running and nothing it typed
    is cut; the install keeps its press and retries after 1, 2, 4, then at most 5 minutes (#6493).
    This delivery backoff survives app restarts, keyed by a hash of the feed and pre-release choice,
    never its private location or a process-local change counter, separately from failed-update backoff; an accepted
    device press survives an app restart (D2), however old, and goes through every install check.
    Local Restart to update releases the updater while waiting, pins its release and source, and
    retries once after at most five minutes, checking the package and machine and asking for fresh
    confirmation. Cancel restart in the banner ends that wait without stopping the host.
    A fresh signed Update now keeps its immediate/departure rules, without inheriting that backoff.
    Repeated delivery refusals keep that install queued; the delivery hold is logged when the
    refused release changes, not once per retry. An Update now whose host has already departed
    and unrelated stop failures still report failure. An install going
    ahead by itself (a device's Install, or Install between turns)
    waits a tick at a time for that, its `waiting` line saying "*why*; it installs once that is
    done", and is checked again once the host has answered (the press, the machine's refusals,
    whether it still goes ahead, and the release, as of then), and the host starts no new probe
    meanwhile. Before a nonlocal update, every other profile's host running from the package is held and
    waited for the same way, since Velopack ends them too, each held again every round and once
    more just before the hand-over, with the package looked at again once they are done (a host
    started meanwhile is held too); one that cannot confirm, or a host of the package no pipe
    reaches, stops the update before anything is stopped. A host of the package that starts during
    the last file scan, after those holds, or one not confirmed as held by its start time, refuses
    the update and this host is started again. Each held host's start time is read when it is
    first held, through its own pipe, and checked once the holds are done: a host that took the pid
    of one that ended while another was waited for is held in turn (another profile's) or refuses
    the update (this profile's, already stopped) rather than being taken for the held one.
    Quitting gives up those waits, never a
    probe. Quit's bounded recovery attempt can time out before the host returns (see below).
    Delivery needs no new updater journal: accepted queued payloads are already flushed to the
    protected delivery queue before acceptance. The stop fence waits for active typing's durable
    result before stopping the pump; the next host restores only authenticated pending IDs under
    fresh account/process authority. Completed or ambiguous sends are never replayed.
  * **Never at startup:** Velopack applies a downloaded release by itself whenever the exe starts,
    by default, a second start that only shows the window included, stopping every process in the
    package. `Program` turns that off (`SetAutoApplyOnStartup(false)`); the release waits for
    Restart to update instead.
  * **A failed download** is tried again in the background, without asking the feed again, ten
    minutes after it failed, then after twice as long each time it fails again in a row, up to
    four hours (`ObservedUpdater.HoldAfter`); the app keeps running throughout, and a check finding
    another release starts the count again. A connection that failed or timed out (an HTTP timeout
    included, still logged as a failure) under an accepted Install or Update now keeps the press and
    its release (#6525): its check and download are tried again by themselves after two minutes,
    doubling to thirty, plus up to a quarter more at random, saved with the press so a restart
    keeps the wait. A refusal (4xx), TLS, a checksum mismatch or a halt still ends the press.
  * A read-only host (`delivery.readOnly`) and one beside a running agent-ha-bridge (G5) update
    like any other: those rules guard what other devices may do (the Home Assistant Install
    button below), and replacing the app and host touches neither the agents' consoles nor
    agent-ha-bridge. That is how a shadow beside agent-ha-bridge keeps itself current.
  * It never installs while another profile's app or host runs from this installation (Velopack
    stops every process in the package and restarts only this profile). Running apps, hosts and
    host launchers are identified by a held process handle, creation time, executable folder and
    command-line profile, never a cached host PID alone: this
    profile's host/launcher pair is not another profile, even without a connected host PID.
    Session consoles and headless keepers run from a runtime copy outside the installation
    ([host-launch.md](host-launch.md)), so their images do not hold the package; they run the old
    version until their next start. The host's unattended update stop still waits for busy headless keepers;
    a person's press waits only up to its bound, then stops over them (#9043, inbox-contract.md §7.6).
    After a stop that went ahead, the new host says once, in its log and to the account's devices,
    what became of each keeper (#8396).
    Either way nothing is installed until every keeper running from anywhere under the installation root
    (`current\` or any slot, since Velopack's apply ends every process under it, #10398) has exited
    (keepers left on a runtime copy don't hold the package and don't block): one still running
    past the app's keeper wait refuses the install whatever the trigger (#10128), and so does a root that can't be read.
    Leftover profile markers alone never block; unreadable process identity still refuses,
    unless the host's own profile pipe (user-checked) proves it (#6497): this profile's host, or
    another profile's signed in to the same account (or both signed out), whose launcher then goes
    with it. Such a profile joins the one transaction: its host is held, any other account's host
    refuses before anything is held or stopped, and just before the hand-over its host is asked
    to stop as a planned replacement, as this profile's is, so its delivery/typing stop lease is
    taken and nothing it is typing is cut (one that refuses because a delivery outlasted its fence
    keeps the update back, and one that does not go refuses it; either way a participant already
    stopped is started again at once). The transaction records it so the next start
    after the update starts its host again (its logon task, else its launcher) unless that profile
    was stopped since or its pipe answers. Its app, if open, is asked to quit first (#7004): a
    request in that profile's folder and a named event, answered on its UI thread. It quits only
    when nothing typed or on its way would be cut (a reply or answer being written, a file being
    read, a failed one kept to send again, anything still on its way, or Launch, Settings or a
    dialog open), and is recorded first so it is started again after the update (`--background`),
    or at once if the update does not go ahead. One that says no keeps the update back, naming the
    profile and why; one opened again during the update refuses it. A host no pipe proves still
    refuses, as does any other profile's app.
    A durable probe owner is spared the hold, never the account check; one whose pipe is dead
    goes on as before but is not restored.
    A demo app is a separate blocking instance, even when it names the updating profile.
    A window swap (#8404) is a second way: `AgentBridge.exe --take-over --profile <profile>` starts
    beside the running window, loads hidden, claims `Local\AgentBridgeApp.<profile>.next` (one
    take-over at a time) and sets `.ready`. The old window, if nothing has quit it, saves its
    placement and whether it was shown (`<profile>-view.<Windows session>.json`, read once; per
    session, as the `Local\` objects are), releases the profile's
    lock and quits; the new one takes the lock and shows as the old one was (or stays in the tray).
    It answers `.show` (a shortcut launch) only after it has the lock, so a take-over that gives up
    never swallows one.
    No lock within 5 s, or another take-over first, and the new one quits without saving its
    placement, leaving the old window up. Nothing starts a take-over yet (#8401).
    An Install pressed on
    another device also waits while the host is not running or its sessions are not yet read in
    full (`sessions.synced`), so that it cannot say whether they are busy. Just before stopping the
    host it asks again: `host.status` from the host itself, and the processes running from the
    package.
  * Those are the machine's refusals, and they never stop checks and downloads (#800: a VM's
    app lost its link to a live host and sat on an old release for ~20 h, one log line saying
    so): a release found behind one is downloaded and offered for Restart to update as ever.
    Only "Download updates automatically" off stops the checks. A refusal in force is logged
    again every hour, with the app's link state while the host is the reason; a device's
    Install held by sessions not yet read in full on a connected host is told as the machine's
    refusal too, and stays queued.
  * **Needs you, never silent (#800):** set to Restart to update, a release that has waited more than six hours
    (`WaitAtMost`, from the first find, restarted only by the person turning the switch back
    on) is told to the owner, whether the machine keeps it from them (the host gone, another
    profile running from here, which is asked once it is that old, the host's status unreadable,
    its sessions unread), it is downloaded and simply not restarted into, or a newer one found since keeps failing to download. The update state the
    devices see carries `waiting` "Needs you: the update to X has waited since T because Y", and
    the app logs that line at most daily. It is a reminder only: nothing installs because of it,
    the phase stays `idle` so the devices keep their Install, and there is no forced install
    after six hours, nor #923's 20-minute grace, since #516 waits for the person's Restart. Set
    to Install between turns, Needs you is said only for what keeps the update from installing:
    the machine refusing, a download failing, or the updater unable to tell whether a question
    waits (above).
    The PWA's update line and the app's rows for other machines show a `waiting` that starts
    with "Needs you" in any phase, in the host's words; acting on it from the phone (Restart to
    update) is #801's.
  * The link to the host lost (not `Connected`, or no `host.status` on it): before refusing again
    the app re-attaches, at once and then backing off to every 30 minutes, and logs what it did
    at most hourly. A connected link is asked for the host's status again. Otherwise, when the
    host answers on its pipe, the link's attempt under way is ended and a new one started
    (`HostConnection.Reconnect`, which never runs two attempts at once). A cancelled reattachment
    also wakes that loop instead of leaving a hung attempt until the updater's next retry.
    Reconnection reconciles the host's authoritative session list by full ID, including removals;
    the list stays incomplete until the host finishes its snapshot, including a resumed one.
    The updater never starts
    a host: whether one runs is the person's, and the app's own start's.
  * A release check the feed refuses for its rate limit (GitHub's unauthenticated 60 requests an
    hour per address, which machines behind one address share) holds the checks off. GitHub's
    release list comes through the machine's release discovery (#530, above), whose refusal says
    so (`ReleaseDiscoveryException.Limited`) with when it will ask GitHub again: GitHub's
    `Retry-After` or the limit's reset, or, when GitHub named no time, its own backoff from a
    minute doubling to an hour, which the hold ends with so the devices are told one time. A
    429, or a 403 whose reason says "rate limit", straight from a feed counts too (any other 403
    is a failure like any other); it holds for an hour, then two hours each time, until one
    succeeds, as Velopack's error carries no headers. The next check is made at the hold's end,
    however recently a press was answered. A check from Settings that succeeds meanwhile ends the
    hold (#934), unless its answer is a copy older than the refusal (the machine's shared one, or
    the CDN's, #927), and a change of source (Include pre-releases, `feed.txt`) drops it. A press from a
    device to Check in the meantime is answered with the refusal and retry time without asking
    the feed. A queued Install stays queued through the hold and resumes at its end without
    another press. An already-downloaded package may still install under the ordinary guards
    without asking the feed again; cache/CDN fallback keeps discovery's existing validation,
    freshness and service-limit rules.
    A known-current machine with nothing newer pending or found keeps that knowledge across
    consecutive refused presses, including a fresh process loaded from persisted `Current`
    before any check succeeds: those presses report `refused`, not `failed`. A real failed
    update or a known newer release still reports failure. Other background refusals report
    `failed` once each time, never over an update made or a press answered in the last day,
    which the devices may not have seen yet. Velopack's `GithubSource` is given
    no token, so the checks are unauthenticated.
  * A discovery hold for an unreachable, refused or unreadable release list uses that same
    durable retry deadline too, not a second 30-minute schedule. A queued Install and its
    downloaded target stay queued while discovery retries; nothing installs on the strength
    of the failed recheck. A successful fresh check resumes the ordinary download and install
    guards, and a source change drops the old source's hold. An accepted Update now stays queued
    past its 15 minutes, across an app restart too: it is carried out from its one saved record (D2),
    departing once.
    Rate-limit refusals still answer a device's Check immediately, as above. Discovery's
    existing validation and verified-fallback rules are unchanged.
  * Settings and the background updates share one updater, and only the release actually
    downloaded is applied (`IUpdater.Ready`), checked again immediately before the host stops: a
    release replaced since (a check from Settings, or "Include pre-releases" or `feed.txt`
    changed, which drops the downloaded release, and any check still running against the old
    source finds nothing) is checked for and downloaded again first.
  * **A download or an install under way finishes, whatever newer release appears** (owner, Nov 23:
    an install on one machine failed 8040 to 8050 when 8051 landed minutes later; `ObservedUpdater`, `AutoUpdaterTests`).
    VelopackUpdater's check drops the package it holds when it finds a newer release, so a check
    from Settings or a tick while a download ran, or while the host stopped for an install, left
    nothing to apply and the install aborted. From the start of a download, and from the moment an
    install is claimed (Restart to update, a device's Install, or the tick's) to its end,
    `ObservedUpdater` answers a check with what was last found and puts it off
    (`CheckDeferred`), and fetches nothing else. A check already running finishes first, and an
    install begins only if the release it chose is still the one ready (nothing is stopped
    otherwise, as above). When the download or install has ended (an applied one exits the app,
    and the new version checks at its start; a failed one leaves the old release running), the
    next tick checks at once, not after the 30 minutes, and the newer release is downloaded and
    offered. A release downloaded and waiting, with no install claimed, is still replaced by the
    next check's newer one, as before. The host restart onto its installed files (#4107) and the
    bounded apply retry (#4093) are unchanged.
  * **Failed-install recovery** (`HostManager.StopAndApplyAsync`, one install at a time: a second
    Restart to update, or a device's Install, while one installs is refused): an install that
    fails attempts recovery before reporting the failure. After a possibly accepted Stop, recovery
    waits for the original PID and start time to depart, even if its pipe closed or still answers;
    only then does the unchanged startup budget begin. After 10 minutes the failure is reported,
    but recovery stays pending while the app runs: late departure starts the replacement without
    another install or Start. The old host is never ended. A later Stop cancels recovery, retaining
    that Stop's marker even if the earlier Stop's reply was lost. A refusal leaves its host alone.
    Quitting gives up probes and applies nothing; its 25-second bound logs a timeout or failure,
    not guaranteed recovery. If the app exits first, its next start or logon task starts the host.
    A logon task that races Start and reports an already-running instance is re-observed, then
    its host must answer before recovery succeeds. A transient startup failure after the update's
    Stop is logged and retried every three seconds while the app runs, including after the
    reporting deadline; it never reapplies the update or nests another recovery operation.
    Retry waits release the lifecycle turn so an ordinary Start can still report its own result.
    Permission, elevation and host refusals remain terminal rather than being retried.
    A refused Stop that discards its marker grants no recovery retries, even if the host stops
    answering; its original refusal is still reported.
  * Only the app's own timer checks and downloads, and only a person's press installs (Restart to
    update here, or Install on another of their devices, below), unless When an update is ready is
    Install between turns, so nothing an agent can reach does. A development copy and the demo
    never update.
* **From another device** (#51, [v1-update.md](protocol/v1-update.md)): the PWA and the app on
  another machine show this machine's updates and ask for a check, or for the latest release to
  be installed now. The app here does it, through the same `AutoUpdater` (`UpdateReporter`
  between the two): it tells its host what the updater is doing (`host.update.report`), which the
  host serves to the account's devices as `update.*`, and takes the presses the host carries in
  its status (`updateAsks`), each once. A check is made at once. A plain Install is refused at once
  if another profile's app or host runs from this installation, or the host is gone; otherwise
  the latest release is found, downloaded and installed at once, over turns running and questions
  waiting (#6504, #6496), once its sessions are read in full, with "Download updates
  automatically" off too: being asked stands in
  for the switch, for that release. The Windows app sends signed Update now instead (above);
  confirmed turns and questions never hold it. How it ended is kept in the profile's settings
  (`lastUpdate`, with the press it answers in `updateRequest` across the restart), so the new
  version reports `updated`, or `failed` if it did not take, and the devices see it; an
  install from the banner that fails is reported `failed` too, as is one from Settings (its
  download included), whose Restart to update, like the banner's, also answers a device's Install
  not yet carried out. A
  press the app comes to more than ten minutes after it was made has lapsed at the host and is
  refused, not carried out late. The presses being carried
  out are kept too (`updateInstallAsked`, `updateCheckAsked`): one left unfinished when the app
  stopped for anything but an update is reported `refused` by its next start, never carried out
  then. Settings and the background updates
  share one `ObservedUpdater`, so a check or download from Settings is reported as well, and a
  release whose download failed is still reported as there, and their downloads take turns
  (Velopack's update lock fails a second rather than waiting): the later one finds the release
  already downloaded. A press within a minute of the last check is answered from it,
  a failed download is not tried again for ten minutes (longer after each further failure), and
  the presses taken are remembered
  across restarts (`updateTaken`) so none is carried out twice; the host takes at most three
  presses of each kind from a device in ten minutes ([v1-update.md](protocol/v1-update.md#how-often)). The host
  takes these presses only through the relay, only from a device listed as a person's (`pwa` or
  `app`, never a machine), and none on a read-only machine (`delivery.readOnly`, or
  agent-ha-bridge running, G5): those rules are #112's for Home Assistant's Install button.
  Package acquisition keeps its accepted release, source fingerprint, checksum and retry attempt
  in `updateDownloadTarget` before downloading; preferences replace atomically, and a failed intent
  write starts no download. Restart retains the ten-minute exponential hold (capped at four hours),
  revalidates the target through normal discovery, and refuses a same-release checksum change,
  including a cached Ready package. A normally discovered new release supersedes the old target
  and hold; a changed source inherits no old hold. A completed journal keeps checksum custody
  without a failed hold if the cache disappears. Completion-save failures are logged, not
  reported as download failures; the independently verified download mark still proves Ready.
  TLS failures name downloading or applying and retain the original exception chain in memory;
  only exception types/HRESULTs persist, not certificate or endpoint text. Recovery neither
  replays Install consent nor retries an apply handoff; TLS, halt, digest and handoff checks remain.
* The host can start an update too: the Home Assistant connector's Install button
  ([ha-connector.md](ha-connector.md), stage 6) for a machine driven from the dashboard. It
  uses the same feed and the app's "Include pre-releases" for its profile
  (`<profile>-settings.json` beside `feed.txt`), downloads, calls
  `WaitExitThenApplyUpdates` (silent, restarting the app with `--background --profile
  <the host's profile>`) and stops as on Ctrl+C. Update.exe applies the release once the host
  has exited, force-stops everything still running from the package folder (the app, and every
  other profile's host), and starts the app again in the background for that profile, which
  starts the host. Another profile's host comes back as after an update from the app: at its next
  start. Hence a read-only host serves no Install button, and an agent's press of it is refused. Update.exe outlives the host
  that started it, so the update hooks may find their ancestry incomplete and leave the host
  alone (`LifecycleGuard`); the app's own start brings it back either way.
* Uninstall (`OnBeforeUninstallFastCallback`) stops the host and removes every profile's logon
  task that runs from this installation's root (#8416; another copy's stays, and this profile's
  own goes even when Task Scheduler cannot show its action),
  the app's `Run` entry, the toast registration and the host's empty logon markers
  (`HKCU\Software\AgentBridge\logon-*`, volatile, [host-launch.md](host-launch.md#restoring-after-a-reboot-or-a-crash)),
  and that key once nothing else is in it. Once the host has stopped and its owned hooks
  are removed, it also deletes the default profile's staged copies
  ([#8716](https://github.com/danswett/agent-bridge/issues/8716)): `app-update-coordinator`,
  `app-update-helper`, and `runtime\mcp` when its `host.json` points into this install's
  root (a shim another copy serves stays). A folder with a link anywhere on its path from the
  volume root down (a parent of the profile, the profile itself, `runtime`, or the folder) is
  kept unread; each folder on that path is held open, not followed, while the delete runs, so none can be swapped for a
  link after the check, and a link inside is removed itself, never entered. A file
  in use stays and is logged. The host's profile (device key,
  account, `config.json`, logs) stays in `%LOCALAPPDATA%\AgentBridge`, like any app's
  data, so a reinstall picks up where it was.

**Completion evidence** ([updater follow-up](https://github.com/danswett/agent-bridge/issues/2869)):
`UpdateApplyCompletion` is a platform-neutral observer seam, not yet wired to apply or
respawn. Its adapter must track the actual apply operation, including delegated workers,
and freshly read the active installation's normalized version. A launcher exit, target
files appearing, or a cached locator version does not establish worker completion.
Each run supplies a new operation generation; evidence with another (or no) generation
is `Unknown`. Adapters must bind it to that operation's actual process, never re-tag a
cached snapshot, and sample the active manifest after completion. Release identity
uses the shared `UpdateVersions` normalizer (whitespace, one optional `v`, metadata
ignored; case-insensitive comparison, as Velopack's own `SemanticVersion`; `0.0.0` unknown).
Only authoritative worker completion, a known zero apply exit code, and the matching
active version produce `Completed`. A known nonzero worker exit produces `Failed`.
Missing evidence, unreadable state, a timeout or a version mismatch stays `Unknown`;
an unknown target is `target-unknown`, never the host's decision code `version-skew`;
none authorizes a retry or claims app/host convergence. Any result arriving at or after
the observation window is `Unknown`, even success. Cancellation stops observation,
not the updater. The asynchronous probe must return promptly and cancel only its wait.
Results retain the operation step, target/observed versions, actual exit/native error
code when available, offset-bearing observation time and monotonic elapsed time,
without copying exception messages or inventing holder PID/path evidence.

### Every switch measures itself (#8398)

D8 (#8397) is that an update leaves the host away for no more than 5 s. Until this there
were three stopwatch cycles from one machine and nothing else, so every switch of a
profile's host now has a record of its phases. It is a measurement and nothing else:
nothing reads it to decide anything, and a record that is missing, from another format,
damaged or over 16 KiB is "no measurement", never an error. Dark: the supervisor's look
(`UpdateSupervisor`) writes it after each switch `HostSwitcher` makes, and nothing in the
product runs the supervisor until `update-owner.json` names it.

**Where.** Beside the install record and the host's proof, one per profile:
`<root>\host-switch.<profile>.json` (the last switch, replaced whole by a rename) and
`host-switch.<profile>.history.json` (the last 50, oldest first). A machine with no
installation (a build folder) has none. (`SwitchRecord` in `AgentBridge.Local/Updates`.)

**The numbers.** *Host away* is the old host gone (`exited`) to the new one serving: the
supervisor's read of its proof (`proved`), or else the later of its pipe listening and its
stores open. It is HostSwitcher's `HostAway`, from the same two instants. Before it, the
*hand-over* (`asked` to `exited`) has its own 3 s budget, and after the start the proof
has its 20 s (HostSwitcher). A switch whose host is away longer than 5 s but proves itself
inside the 20 s stays switched, its line says `slow (over 5 s)` and the switcher's own
report says `slow: the host was away N s (over 5 s)` (#10749, owner decision d1 = c:
slowness is never a reason to go back); a failed proof says `failed`. The look logs the
line and writes the record once the switch is over, so no step of it waits for them. Marks of
one process are compared on its monotonic clock, marks of two by wall clock, and where that
clock went back in between the phase reads `?`, never a negative time:

```
switch: host away 0.7 s (hand-over 0.4 of 3: ask->stop ?, stop->exit ?; exit->start 0.0, start->pipe ?, pipe->stores ?, start->proof 0.7 of 20; relay ?; keepers ?/? by ?; sessions ?/?) 0.1.4 -> 0.1.5 cause=update by=supervisor layout=? arch=?
```

**The host's own record.** A restart from Settings, a stop or a crash is no switch the
supervisor makes, so the host keeps its own record of every stop and start beside the
supervisor's: `host-switch.<profile>.host.json` and its `.history.json`
(`HostSwitch`). Whoever leaves writes it and whoever comes back completes it. Leaving:
`asked` (who and why: `cause=` `update`, `restart`, `stop` or `unknown`, and `by=`; an ask
while another stop holds its fence is not its cause, and a fence given back takes its ask
with it), `closed` (the stop committed, or for an update's stop the fence it took before
suspending the keepers, with the keepers and sessions counted then), `exited` (its last
act). Coming back: `started` (the process's own start, wall clock), `pipe`, `stores`,
`relay`, `keeper1` and `keepers` (the first headless keeper registered again, and the last
of those that did within 60 s). *Host away* is `exited` to the later of `pipe` and
`stores`, as above. A host that starts and never serves does not restart the clock. One
line per completed switch in `host.log`. A call notes the time and returns; the record is
read and written, and every line logged, on the pool behind the caller, never under the
measurement's lock. The one wait is the last write before the process ends, 250 ms at
most; a write still queued after it is dropped, so it never lands over the next host's
record. The host creates its `HostSwitch` only where `update-owner.json` names the
supervisor; elsewhere it measures nothing and nothing changes. There it is told at each
point of its start and its leaving: the app's, the console's and an update's stops once
their fence is held (and again when it is given back), a restart's commit, the pipe
listening, serving, the relay connected and each keeper registering; and `host.status`
carries the last switch as the optional `lastSwitch` ([local-pipe.md](protocol/local-pipe.md)),
built behind the measurement's notice so the status reads one value under its lock. The
measurement adds up to three `host.status` events per start and the 250 ms exit wait.

**A crash.** The launcher writes what it saw as the host's process ended (exit code, and
whether that is a crash) to a file of its own, `host-switch.<profile>.host.exit.json`, one
write at a time in the order seen and behind the restart, never the host's record itself,
so it can never land over one a running host is completing. The next host reads both: a
crash of a host that had served becomes a departure of its own (`cause=crash`), one of a
start that never served keeps the first departure, and either adds `crash=0x...` to the
line; a sight older than the record's last mark changes nothing, and a host that found
the profile taken (exit 3) tells nothing. Told only by a launcher
that serves a profile (not a shadow run), and only where `update-owner.json` names the
supervisor (`LauncherExits`).

### Releases and updates: every merge to main is a pre-release

**Planned change (owner decision, Nov 23, as Eng R8b ruled; proposed, not yet built).** Main is green on build and test only.
Packing, the installer check, `sign`, `attest` and `vpk` stay in `ci.yml` as non-required jobs, so they hold neither main nor
a merge. The release train never rebuilds; #3769 (merged) is only its commit selector, which requires both architectures'
package artifacts (the Arm64 jobs may be red). **Proposed, a separate change:** the train installs and self-tests those exact
bytes before it publishes, and a failure publishes nothing and raises an alert, so a bad installer blocks the release, not a
merge. `publish` is then the train's, and release order is the train's. Until that is built, what follows is what runs. The speed plan and the main concurrency
change (every push to main runs at once, in a group of its own) are in quality/README.md, "CI: speed, runners and what gates main".

CI's `publish` job (`.github/workflows/ci.yml`) makes every push to `main` whose CI built the
app a GitHub pre-release, `v0.1.<n>`, of the whole package. A change the app's jobs don't
select (docs only, say) builds and publishes nothing. Installed copies include pre-releases by
default and download them in the background, then wait for the person's **Restart to update**
(Updates in the background, above); Settings, **Check for updates** and **Restart to update**,
downloads and installs at once, as does the Home Assistant
connector's Install button on a machine the dashboard drives.

* **Version** `0.1.<CI run number>`. The number is the CI workflow's own count, shared by pull
  requests and pushes, so main's versions only rise, with gaps; a re-run keeps its number.
  Renaming or recreating `ci.yml` starts the count at 1 again, below every release, and no
  installed copy would ever take one: move the minor version up (`0.2.<n>`) in the same change.
* **When:** after every check job CI selected on that commit has passed, the app jobs among
  them: the `product` tests (Linux, Windows x64 and Windows on Arm), `app-pack`, `app` and
  `app-installer` (x64 and Arm64: build, pack, self-test, install), and whichever PWA, Home Assistant, spike and light
  jobs ran, none of which may have failed or been cancelled. Main's CI plans from its last passed
  commit, so an app change whose own run was replaced while waiting is built by the next run.
  It runs for pushes to `danswett/agent-bridge`'s `main` only: never a pull
  request or a fork. It
  is the only job with `contents: write` (CI's other writes are `attest`'s `attestations: write`
  and `id-token: write`, and main's `relay-image-sarif` job's `security-events: write`, which
  uploads the relay image's scan to code scanning), and runs one at a time (concurrency group
  `publish-prerelease`), and publishes each version once, never one older than any already
  out and never from a commit that doesn't hold the latest release's commit, so release order
  doesn't rest on the order main's CI runs go in (every push and re-run has its own group and
  they run at once): a run publishes even after `main` has moved on, app changes
  or not, as long as its commit is on main's line as `publish` reads it under the lock; main's later run then publishes its own
  higher version over it (#4104: standing aside whenever main had since changed the app left every 40-60 minute run stale while
  merges kept coming). The trade (#938): when GitHub numbered a descendant's run lower, that version is refused once this one is
  out, and its app change waits for main's next run, which plans from the latest release: delayed, not lost. Releases are
  spaced 15 minutes apart (**Spacing**, below). And one that reaches `publish` after a newer release publishes nothing. Its group keeps every
  waiting publish (`queue: max`, up to 100; GitHub cancels one arriving to a full queue, never
  one already waiting), where by default the next to arrive would replace the one waiting, so a
  re-run of an old run could leave a newer run's app unpublished; the order waiting publishes
  start in is not promised, which is why the checks above keep the order. With signing on, the
  `sign` job (Signing, above) runs between `publish-gate` and `publish`, and `publish` runs only
  once `sign` has succeeded, so it never falls back to the unsigned packages.
* **Spacing** (owner decision, Nov 23, relayed by Eng R8b; it supersedes "As often as green", Nov 23 ~13:30 PT via Chief
  S18): a green run publishes only if the newest published release, of any version or kind, is at least 15 minutes old,
  its age read from the API's `published_at` under the publish lock (the native Quality CLI's `release-spacing` command). A run inside that, or
  one that can't read a release's time or finds it in the future, publishes nothing, warns, and sets the step output
  `deferred=true`; it leaves no release, draft or tag. Its changes are never dropped, even when main goes idle:
  `publish-pending.yml` runs the native Quality CLI's `publish-pending --repository OWNER/REPO` when each push run of CI on main finishes
  (then with `--wait-minutes 16`: it waits for the window to open, then checks once more) and on a 5-minute schedule (one check, unless the train waits; GitHub
  can delay that schedule by hours on a busy repository). On the release train (`AB_CI_RELEASE_TRAIN`, with
  `--release-train true`; Full finishing on main wakes it too) a push publishes nothing, so it instead dispatches `ci.yml`
  with `release=train` and `use_ab_ci` (the release pool) for the newest fully green main commit (its R0 and R1 passed; up to 8 hours behind
  the head on main's first-parent line, with no revert after it; named in the `commit` input when it isn't the head) once the newest
  release is 4 hours old, the daily ring isn't red, that commit follows the latest release, no release run is going and no train for it got past
  the plan guard (one the guard refused may go again after an hour). A train waiting for its window (any wake, the schedule's
  or a dispatch's too) sleeps toward it within `--wait-minutes`, then chains the next check by dispatching `publish-pending.yml`
  unless a schedule or dispatch run of it is queued already (#10362; the schedule gapped over 4 hours on Dec 27). Its own API reads count against the budget, so a run ends within the job's 25-minute timeout. A red, stale
  or missing daily ring waits likewise (a 30-minute retry, so the run sleeps its whole budget and chains; each chained run re-reads the ring, about every 16 minutes), since a later scheduled CI or Ring
  isn't a wake (#10375). A release run still going waits likewise (rechecked every 10 minutes), and a transient read
  failure after a sleep is retried each minute within the budget, then chains toward the last known window. The job's
  `publish-pending` concurrency group runs one check at a time; a wake whose job its `if:` skips never enters it. Otherwise
  it takes main's newest finished CI run whose
  `quality-gate` and `publish` jobs succeeded (a run red only by the waived Arm64 leg counts) and, once no newer run is
  still going (a run going 3 hours is stuck and holds nothing), that run's version is above every release and untagged,
  its commit follows the latest release's and the window is open, re-runs its `publish` job, at most 4 times. So a release
  at T and a green run at T+5 with no push after it publishes at about T+15 (the run that CI's completion woke waits for it).
  A read that fails there re-runs nothing and is tried on the next tick. A run that does pass later publishes them first
  (CI's release debt). Every publish, a re-run or a dispatch's too, is a `publish` job in the one `publish-prerelease`
  group, so two never run at once. Only the spacing is held: every other check above runs first. **Critical fix:**
  `-SkipSpacing -SkipSpacingReason <why>` publishes inside the 15 minutes, with a warning and a line in the release notes
  naming the override, who ran it and why; no reason, no publish. CI passes them from a `workflow_dispatch` on `main`, its
  `critical-release` box and `critical-reason` text, which only someone with write access can run (never a label or
  anything a pull request sets); the plan job lets it through only on `main` with a reason, at once, before any build.
  Only Quality runs it, on an owner or Chief call; `use_ab_ci` (on by default) runs its plan, Windows product shards,
  product-complete and light jobs (and, with `AB_CI_RELEASE_RUNNER` `true`, its gates) on the release pool, `ab-ci-release`, instead of waiting for hosted runners (quality/README.md,
  routing guard; docs/design/ci-runners.md). A `release=dev` or `release=train` dispatch on `main` also releases
  (only once main's R0 and R1 passed that commit, quality/README.md), but keeps the spacing. (The workflow parts are Quality's to apply; until then there is no
  override, and a deferred run waits for main's next run that passes.)
* **What:** `build/publish-prerelease.ps1` uploads `app-pack (win-x64)`'s folder with `vpk upload github
  --pre` as a draft, then the Arm64 producer's into the same draft (`--merge`, its own channel), adds
  each `assets.<channel>.json` and the notes, and only then publishes it, creating the tag
  `v<version>` on the exact commit; a client never sees half a release, nor a release with one
  architecture (the script refuses to publish without both folders). Assets retain x64's original
  package/feed identities (`v0.1.583`, published by hand), with branded public downloads:
  `AgentBridgeApp-<v>-full.nupkg`, `AgentBridgeApp-<v>-delta.nupkg`,
  `Slipgates-win-Setup.exe`, `Slipgates-win-Portable.zip`, `releases.win.json`
  (this version's packages), `RELEASES` and `assets.win.json`; and Arm64's beside them,
  `AgentBridgeApp-<v>-win-arm64-full.nupkg`, `AgentBridgeApp-<v>-win-arm64-delta.nupkg`,
  `Slipgates-win-arm64-Setup.exe`, `Slipgates-win-arm64-Portable.zip`,
  `releases.win-arm64.json` and `assets.win-arm64.json`. Before anything goes up it checks that
  each folder's app is built for its channel's machine, so an Arm64 package can never land in
  x64's feed.
  `vpk 1.2.161` derives Setup/Portable names from pack ID, not `--packTitle`, and has no separate
  filename option. After packing, `pack-app.ps1` renames only those two downloads and their
  `assets.<channel>.json` upload-index entries, before signature verification or upload.
  The files' bytes and signatures, pack ID `AgentBridgeApp`, `.nupkg`/delta names, channel feeds
  and `%LOCALAPPDATA%\AgentBridgeApp` install folder stay unchanged. `releases.<channel>.json`
  lists only the unchanged packages. Older releases keep their actual historical asset names;
  do not construct new-name URLs for them or replace historical CDN evidence with invented names.
  Manifest v1 and site links must use the actual uploaded branded installers together (#1177),
  with complete dual-architecture metadata and required SHA-256; otherwise keep the release-page
  fallback rather than a partial or old-name manifest. Portable files do not expand schema v1.
  The additive `agent-bridge-quality app-asset-name` query resolves `channel --runtime win-x64`
  (or `--channel win`), `name --channel win --type Full --version 0.1.600`, and
  `full-version --channel win --file-name AgentBridgeApp-0.1.600-full.nupkg` offline.
  Installer/Portable naming takes `--product-name Slipgates` explicitly; project-property
  and branding resolution are not ported. Full/Delta retain the pack ID, not that product name.
  Package versions require nonempty dot-separated prerelease/build identifiers, preserved
  as supplied.
  Full-version queries return `no-match` (exit 1) for another channel/type and safe errors
  (exit 2) for invalid input. The command self-registers before global catalog option parsing;
  no app project, assembly, catalog, PowerShell, rename or network is needed. Existing
  PowerShell callers and packaging/publishing behavior remain unchanged.
  The additive offline `agent-bridge-quality app-feed-check --feed FILE --channel win|win-arm64
  --version SEMVER --dir DIR --types Full[,Delta]` validates exactly the expected package entries,
  case-sensitive package metadata, size and local SHA256. It opens only generated expected leaves,
  refuses malformed or unreadable inputs and changes no files. This ports `Get-AppFeedProblem`
  without activating callers or retiring `build/app-channels.ps1`.
* **Release notes:** `agent-bridge-quality release-notes gather` and `render` produce notes
  from commits since the latest release, newest first (GitHub's compare API; the commit alone
  when that cannot be read), and `pack-app.ps1 -ReleaseNotes` packs them
  (`vpk pack --releaseNotes`), so they are in the feed's `NotesMarkdown` for an installed copy
  to show after it updates.
  The public GitHub release additionally carries GitHub-generated change notes: merged PRs,
  contributors and the full changelog, without the package notes' 15-commit cap.
  `publish-prerelease.ps1` generates these under its publish lock, comparing the previous
  published version (including pre-releases, excluding drafts) to this build's exact commit.
  This includes changes from merges that did not publish. It retains the install instructions
  and CI provenance; a failed or empty notes response stops publication before uploading or
  replacing a draft, rather than silently publishing installation-only notes. PR dry runs
  remain read-only and exercise the generation/failure behavior through stand-in tests.
* **Deltas:** `pack-app.ps1 -DeltaFrom` empties its releases folder, downloads the latest
  release's full package of its own channel (`vpk download github --pre --channel <channel>`)
  and, if it is older, puts it there, so
  `vpk pack` builds a delta from it. Another merge may publish between that pack and this one's
  publish, so under the lock the script checks the delta again: `vpk delta patch` on the latest
  release's full package must rebuild this version's full package byte for byte. If it does not
  (or there is no delta), it is rebuilt from that release with `vpk delta generate` and checked
  the same way; if that fails too, the full package is published alone, with a warning, since a
  wrong delta would cost every copy a failed patch first. The app downloads only full packages
  since #719 (its checksum check, above), so the deltas are published but not downloaded by the
  app. Each architecture's delta is checked against the same channel's
  package; the first release with Arm64 in it has no Arm64 base, so it publishes Arm64's full
  package alone (with the warning) and x64's delta as usual.
* **Once per version:** a version whose tag exists is skipped, so re-running a run publishes
  nothing twice. A version older than one already published is skipped (two merges close
  together, the later one's build first). So is a version whose commit doesn't hold the
  latest release's commit (`compare` says it is behind): an ancestor's run created after its
  descendant's has the higher number, and would otherwise take installed copies back to older
  code; a commit off that line, or a tag or comparison that can't be read, stops the publish.
  A draft left by a failed attempt is deleted and the version uploaded again.
* **Pruning:** the newest 20 pre-releases stay; older ones are deleted with their assets, and
  their tags stay. A full (non-pre-release) release, a draft, or a release not tagged
  `v<major>.<minor>.<patch>` is never touched.
* **GitHub failing a call:** listing and deleting releases are each tried 3 times (waits of 2 s
  and 8 s), because GitHub's API now and then fails a single call. A DELETE that failed but went
  through counts as done. Pruning that still fails, after the release is out, is a warning, not a
  red `main`; the next publish prunes again. A leftover draft that can't be deleted still stops the
  publish before anything is uploaded (#907).
* **Pull requests** prove it without publishing: each `app-pack` job runs the same script with
  `-DryRun` on its own folder, which checks the folder and its delta against the latest release
  as above, has vpk read it into a scratch feed (`vpk upload local`) that must list that
    channel's packages once each, with this pack id, version, type, size and hash, and nothing else,
  and prints what it would upload, publish and prune against the real releases (in the job
  summary too), writing nothing.
* **Release builds only.** The `app-pack` job packs with `pack-app.ps1 -Release` exactly when the run
  publishes (`APP_RELEASE`: a push to `danswett/agent-bridge`'s main), which builds the host with
  `-p:AgentBridgeRelease=true`, so it carries the assembly metadata `AgentBridgeRelease=true`.
  Every pull request and fork packs a dev host. Three checks hold that: `pack-app.ps1` reads the
  host it published with the native `host-build-identity` command and stops on reader failure
  or if it is not the build asked for; the
  `app-pack` job uses `agent-bridge-quality host-build-identity --path FILE` to assert the packed host
  is a release build exactly when the run publishes, and that the property makes one;
  and `publish-prerelease.ps1` refuses to publish a package whose host
  is a dev build (a dry run only says so). What a release build changes, all keyed off the host's
  `IsDevBuild()`:
  * The Home Assistant connector may write to a Home Assistant not marked
    `homeAssistant.disposable` (`HaGate`, design G6). Everything else in its gate still holds:
    enabled, a base URL and token, and agent-ha-bridge not running for this user (G5).
  * hello's `machine.dev` is left out, so the PWA's and app's machine status and the app's
    Settings show the version without "(dev)"; the local API's status `dev` is false.
  * The connector's capabilities attribute `dev` is false.
  * The shadow ledger records `hostDev` false (`ha shadow` reports it), and `ha status` no
    longer gives the G6 refusal.

  No other runtime behavior reads it: not updates, delivery, migration or the relay.

  The offline `agent-bridge-quality host-build-identity --path FILE` command used by CI
  prints `release` or `dev` from PE metadata in a supplied DLL or the exact
  `lib/app/agent-bridge-host.dll` entry of a nupkg, without loading or executing it.
  Missing/unreadable inputs and malformed archives/metadata fail visibly with exit 2.
  This is a build-flavor marker, not signing or publisher verification.
  `pack-app.ps1` runs the native reader through the .NET 10 SDK, building the Quality
  tool if needed; `publish-prerelease.ps1` and the retained script fixtures still use
  `build/host-identity.ps1`. Neither reader loads or executes the host.
* A pre-release is unsigned until the owner turns signing on (Signing, below), but attested: once `publish` has uploaded it (not on a
  re-run that finds it already out, whose rebuilt SBOMs would not be of it), CI's `attest` job downloads
  the release's packages back (the full and delta packages, `Setup.exe` and `Portable.zip` of
  each architecture) and records, in GitHub's attestation store, SLSA build provenance for each
  (the workflow run and commit that built it) and its architecture's CycloneDX SBOM (every
  NuGet package and project in the published folder, read from its `.deps.json` files by Trivy
  in the `app-pack` job, which keeps it as the `sbom-<runtime>-<version>` artifact on every build).
  A train whose commit is behind main's head gets its provenance from `attest-train.yml`, which
  `attest` dispatches on the release tag, so the source named is the train's commit (#9009).
  `attest-train.yml` attests only if the run it names is CI's `Release train <commit>` run of that commit.
  `attest` waits on that run, so a train whose provenance run fails or never starts is red (#9012).
  To check a download: `gh attestation verify Slipgates-win-Setup.exe -R
  danswett/agent-bridge`, and add `--predicate-type https://cyclonedx.org/bom` for the SBOM.

To install the latest, download the installer for the machine from the newest pre-release at
<https://github.com/danswett/agent-bridge/releases> and run it (unsigned, or signed by a publisher
SmartScreen does not know yet: More info, then Run anyway):

| Machine | Installer |
|---|---|
| x64 (Intel or AMD) | `Slipgates-win-Setup.exe` |
| Windows on Arm (Snapdragon and other Arm64) | `Slipgates-win-arm64-Setup.exe` |

Settings, System, About, "System type" says which. The Arm64 installer refuses an x64 machine.
The x64 one does install on Windows on Arm, but runs under emulation, which is untested (#222),
and keeps updating from the x64 channel: to move such a copy to Arm64, uninstall it and install
the Arm64 one (the host's profile in `%LOCALAPPDATA%\AgentBridge` stays). From a shell:

```powershell
$arm = (Get-CimInstance Win32_Processor | Select-Object -First 1).Architecture -eq 12   # 12: ARM64, also from an emulated shell
$setup = if ($arm) { 'Slipgates-win-arm64-Setup.exe' } else { 'Slipgates-win-Setup.exe' }
$tag = gh release list -R danswett/agent-bridge -L 1 --exclude-drafts --json tagName --jq '.[0].tagName'
gh release download $tag -R danswett/agent-bridge -p $setup
& ".\$setup"
```

(`gh release download` without a tag takes the latest full release, and there is none yet.)
From then on it downloads the newest pre-release by itself ("Download updates automatically") and
offers **Restart to update**, or Settings, **Check for updates**, then **Restart to update**,
takes it there at once; turning off "Include
pre-releases" in Settings stops it finding them until there are full releases.

### The release train (#2225)

A newer proposal places this train after the R1 ring, with a meaningful-change gate and set cadences: [validation rings and release train](design/validation-rings-and-release-train.md).

**Design, not yet built here:** `.github/workflows/release-train.yml` has never existed on `main`; what exists is the commit selector,
`build/select-release-commit.ps1`, and its fixtures. The train is to be a second way to publish, apart from merging: it is to run hourly
(and by hand, `workflow_dispatch`) and publish the newest `main` commit whose FAST lane and FULL lane both passed (below).
Merging is never to wait for it, and it is never to block a merge. Everything below is that design unless it says the selector does it.

**Why.** Each push to `main` used to cancel the run waiting before it (the shared group `ci-main`), and a
superseded run that went green published nothing when `main`'s head had since changed the
app. While merges arrive faster than the app's CI finishes, nothing was released: none was from
15:36 PT on Nov 22. The train is to publish what was verified, whatever has merged since. Every push to main now runs
at once, in a group of its own; app changes a failed or unpublished run left reach a later run's
cumulative plan. Since #4104 `ci.yml`'s `publish` no longer stands aside for a later app change,
so a green run publishes its own commit without waiting for the train.

* **Which commit** (`build/select-release-commit.ps1`, fixtures in
  `build/test-select-release-commit.ps1`; the shared FULL-run lookup/selection boundary is native
  `release-full-run` in `tools/AgentBridge.Quality`, tested by `ReleaseFullRunCommandTests`).
  Build that tool in Release before using the selector's GitHub gathering.
  `main`'s push runs, newest first, each as its latest
  attempt (a successful re-run counts). The first that has all of these:
  - **FAST:** `quality-gate` and the x64 `app` job succeeded; a cancelled or superseded run counts only if those
    both did. **And FULL**, once `full.yml` exists (S2, #4104; not built yet, see quality/README.md; the selector already requires it): the
    same commit's FULL run, found by its `head_sha`, finished with `full-gate` (the aggregate, which fails when a lane it selected was skipped),
    the x64 self-test, pack and installer, and the **Arm64 pack** succeeded, and no other job red. **What runs the app on Arm64 is waived**: its
    self-test and tests, and its installer (it installs and starts the app: the Arm64 self-test, #4159), **recorded, never silent**: the publish summary lists
    each waived Arm64 result, and a red one also opens the full-red alert (to be written) while publish continues. **x64 is strict**: its self-test, pack, installer and
    SBOM are all required, and an absent or skipped x64 job is no pass. The Arm64 package is never optional, and its SBOM must be there. A commit with no FULL run yet is not publishable; the train
    is to dispatch one, and a later hourly run picks it up. **Arm64 does not gate** the self-test (owner decision, applying the Nov 18 tiered gating, recorded at [#2454](https://github.com/danswett/agent-bridge/issues/2454#issuecomment-7091772336); relay receipt [#2454](https://github.com/danswett/agent-bridge/issues/2454#issuecomment-7092103546)): its self-test, tests and installer (the Arm64 `app` self-test, the
    Arm64 `app-installer`, and `product` on Windows on Arm) still run and report, but a run that is red only for those is
    publishable (its Arm64 pack must still have succeeded), but **no other job may have failed or timed out** (nor, in a failed run, been
    cancelled), since quality-gate leaves relay-image-sarif, sign, publish and attest out; the selector
    reads every job's latest-attempt conclusion for this. A timed-out or unfinished run never counts;
  - **what it relied on is green too** (#2454, item A). A run's plan job records which in-flight parent run it relied on to test only
    its own change (`plan-base: base=<sha> relied-parent=<sha|none>`). Such a run counts only if that parent, and the parent it relied
    on, back to a run that relied on none, passed these same checks and did not end cancelled (a cancelled parent never tested its
    change): the commit holds the parent's change, which the run never tested. A parent still running, or not among the runs read, does
    not count either, so the train waits for a later run that covers it. A run with no record relied on nothing;
  - its commit follows the latest release's commit;
  - its run number, the version's last part, is above every published version;
  - the **packages, the SBOMs and the installer inputs** of both architectures (x64 and Arm64; the train's verify downloads the inputs) are all there, unexpired (that commit's FULL run keeps the packages and SBOMs 30 days but the installer inputs only **7**, so a commit is publishable for 7 days after its FULL run: **the train must run within 7 days**, and a commit whose input has expired is skipped, never published without it), under the FAST run's number (never FULL's own run number); the version is read from their names. The FULL run is the one for that commit's head_sha, started by a push or a workflow_run on main: a run found any other way, or by branch, does not count.

  One that fails a rule is skipped for the next newest. If the first one found is already
  released, nothing is published and the run does nothing, so an hourly run with nothing new is
  a no-op.

  **Policy (owner decision relayed by Chief, recorded at [#2454](https://github.com/danswett/agent-bridge/issues/2454#issuecomment-7092103546); it replaces Chief's strict-selector ruling of the same evening):** Arm64 jobs no longer gate merge-rule, quality-gate, publish-gate or the train. A train release still needs both architectures' package artifacts, so an Arm64 job that produced no package is skipped for the next newest commit, not published without Arm64.

  **Publishing never ships a failed Arm64 package ([#8412](https://github.com/danswett/agent-bridge/issues/8412)):** the waiver above is for merging and for releasing x64. When the run's `app-installer (win-arm64)` (Arm64's own installed self-test, retried once) did not pass, `publish-gate` says so in its summary and the release goes out x64-only (`publish-prerelease.ps1 -Omit win-arm64`): its notes say why, the Beta download manifest stays on the last release that has both installers, and Arm64 copies stay on the last release that carries Arm64, which pruning keeps and Arm64's next delta is built from. x64 is never left out.
* **How (design).** The train is to download that commit's FULL run's packages (the bytes CI built and checked, never a
  rebuild) and runs `build/publish-prerelease.ps1` for them with `-MainHead` set to the chosen
  commit. It is to share `ci.yml`'s `publish-prerelease` concurrency group, and the script still
  refuses a version already out, an older one, or a commit behind the latest release, so the
  train and `ci.yml`'s `publish` job can run side by side without publishing twice. Neither
  stands aside for a later app change any more (#4104): the train is to publish the newest verified
  commit, and a later change is the next verified commit's to publish.
* **Verify before publishing (design).** A `verify` job per architecture is to download the chosen FULL run's
  release files and installer input, never rebuild them, and use `Assert-AppInstallerInput`
  ([installer input](../build/app-installer-input.ps1)) to refuse missing, foreign or altered bytes before installing.
  It is to install per user and self-test the installed app, as `ci.yml`'s `app-installer` does.
  `publish` is to require both architectures' artifact checks and x64's installed self-test; a failure there
  publishes nothing. **Arm64's installed-app self-test runs and reports, but does not gate**, under the policy
  above; its package's presence, hash and manifest remain hard checks. The planned `alert` job is to fail the
  train run with the chosen commit and CI run named. A red run is the alert; no separate notification is implemented.
  These train jobs are not on main yet.
* **CDN refresh after publishing (design).** A `purge` job is to follow a successful train `publish` on main,
  using the existing `release-purge` environment's `CF_PURGE_TOKEN` (Cache Purge on the zone only) and `CF_ZONE_ID`.
  It is to purge the relay's `per_page=10` and `per_page=100` list URLs by URL, re-fetch for up to a minute,
  and fail the run visibly if either lacks the published tag in a fresh copy. It must never unpublish.
  Today [release-feed-deploy.yml](../.github/workflows/release-feed-deploy.yml) purges and checks freshness
  after a Worker deployment, not after each release; the train's published-tag check is not implemented.
* **Dry run (design).** A planned `workflow_dispatch` `dry_run` input is to pick the commit and verify both
  architectures under the same gates as a real train run, then stop without publishing, a Beta manifest or a purge.
  A `dry-run-report` job is to summarize what would publish and fail when verification would block publication.
  Neither input nor job exists on main. Before removing `ci.yml`'s `publish`, prove a green train dry run
  and then a real train release; CI still owns publishing today.
* **Signing (design).** The train is to have no sign step. While `APP_SIGNING` is unset it is to publish unsigned,
  as `ci.yml` does. When `APP_SIGNING` is anything but unset or `false` (`true` in any case, spaces ignored, or a value it does not know) it is to refuse and fail the run, never publishing
  unsigned, until it gains the sign step (the selector's `Assert-TrainMayPublish` already does this).
* **Not covered yet:** `attest` and the Beta manifest step belong to `ci.yml`'s `publish` job,
  so a train release is to carry neither until they are added.

### Signing

The owner chose **Azure Artifact Signing** (formerly Trusted Signing), reached from CI over
OIDC (#734). The code is in place but **off**: until the owner turns it on, every release is
unsigned, as before, and an unsigned release is a legacy build, not a dogfood-ready one. A
downloaded `Setup.exe` then meets SmartScreen and, where it is on, Smart App Control.

**How it signs.** In a job of its own, `sign`, which runs only for the commit `main` is at, after
every check has passed (`publish-gate`), and with signing on. Signing is kept out of the jobs
that build and run the app: `app-pack` publishes and packs unsigned, and `app` self-tests
those bytes, with no OIDC token and no Azure session. Each producer uploads its publish folder
before anything runs the app from it, whether signing is on or off. The `sign` job downloads both folders,
builds the repo-side `tools/AgentBridge.Quality` tool from the tested commit for notes and
metadata checks, and runs its native
`release-notes gather` and `release-notes render` commands before Azure sign-in. This is
source build and execution inside the signing job, which already has `id-token: write` and
the `signing` environment; being before sign-in does not remove that job-level authority.
The app and host are never rebuilt or self-tested there: `build/pack-app.ps1 -PackOnly` reads the
downloaded folders, checks their files, host build and architecture, and packs them,
publishing nothing. Its native metadata reader uses `dotnet run`, which can rebuild the Quality
tool but never loads or executes the host. After notes generation, `azure/login` signs in to
Azure with the run's OIDC token: no secret,
password or certificate is stored anywhere, and the signing key never leaves Artifact Signing's
HSM. `build/app-signing.ps1` writes the `metadata.json` (endpoint, account and certificate
profile, and only the Azure CLI credential allowed), and `pack-app.ps1 -AzureTrustedSignFile`
hands it to `vpk pack`, which signs through signtool and the Artifact Signing plug-in (on .NET
8), with an RFC 3161 timestamp from `timestamp.acs.microsoft.com`, every executable it packs and
`Setup.exe`, before it builds the delta and the installer. Both architectures are signed in that
one job (on x64, since signing only reads the Arm64 files), so a release is signed whole or not
at all; a signing failure fails the job, and `publish`, which needs it, does not run. The job
signs out of Azure after it, and `publish` takes the signed packages. With signing off, `sign`
only notes that on Linux and `publish` takes `app-pack`'s unsigned packages, as before.

**What is checked, and where.** With signing on, nothing unsigned is published:

* `pack-app.ps1 -RequireSignature -SignerEku <eku>` refuses before it builds anything if signing
  could not happen (`-NoPack`, no signing argument, no metadata file). After `vpk pack` it checks,
  of the version it just packed: `Setup.exe`; in the full package, every `.exe`, `.dll` and
  `.node`, which must include `AgentBridge.exe`, `agent-bridge-host.exe`,
    `agent-bridge-hostw.exe`, the NativeAOT `agent-bridge-host-hook.exe` and
    `agent-bridge-injector.exe`,     the updater (`Squirrel.exe`) and the one launcher stub vpk names after
        the pack title, `lib\app\Agent Bridge_ExecutionStub.exe`; and in `Portable.zip`, the same
        executables under `current\` and, at its root, exactly `Update.exe` and the launcher
        `Agent Bridge.exe`. Each must have a valid Authenticode signature. Ours (`AgentBridge*`,
  `agent-bridge*`, the updater, the stub, the launcher and `Setup.exe`) must be signed by the
  pinned publisher: a certificate with the code-signing EKU, Artifact Signing's Public Trust EKU
  and the owner's own identity EKU (`1.3.6.1.4.1.311.97.x.y.z.w`, which the owner's validated
  identity alone has), and a timestamp, so the signature outlives the short-lived certificate.
  Anything else in the package (the .NET runtime, the Windows App SDK) must carry its vendor's
  valid signature.
* `publish-prerelease.ps1 -RequireSignature -SignerEku <eku>` checks each architecture's folder
  again, and that both have the same signer, before anything is created. Then, with the draft's
  assets uploaded and before it is published, it downloads each architecture's full and delta
  packages, `Setup.exe`, `Portable.zip` and feed back from the draft, compares their SHA-256 with
  what it checked, checks the feed lists only those packages, once each, with this pack id,
  version and type (full or delta), their sizes and hashes, and
  checks the signatures once more. Any difference leaves the release a draft.
* Authenticode covers the executables and `Setup.exe`. The `.nupkg` packages (full and delta) are
  zip files and carry no Authenticode signature: their integrity is the feed's SHA-256 and size,
  which the updater checks, the delta's rebuild check, and the release's attestations (above).

**Turning it on** is the owner's, outside this repository, in this order:

1. An Azure subscription with an Artifact Signing account, identity validation of the publisher
   and a **Public Trust** certificate profile.
2. An Entra app registration with one federated credential, subject
   `repo:danswett/agent-bridge:environment:signing`, given the *Artifact Signing Certificate
   Profile Signer* role on that profile only.
3. A GitHub environment `signing`, deployable from `main` only, with the variables
   `APP_SIGNING_CLIENT_ID`, `APP_SIGNING_TENANT_ID`, `APP_SIGNING_ENDPOINT` (for example
   `https://wus2.codesigning.azure.net/`), `APP_SIGNING_ACCOUNT` and `APP_SIGNING_PROFILE` (or the
   same as repository variables). None of them is a secret.
4. Repository variables `APP_SIGNING_IDENTITY_EKU` (the identity's EKU from the certificate
   profile) and, last, `APP_SIGNING` = `true`. These two are repository variables because the
   `publish` job, which checks the signatures, has no environment.

From the next push to main, both architectures are signed and checked. If any step fails (a
missing variable, a refused sign-in, a file the publisher did not sign), that push publishes
nothing; it never falls back to unsigned. Unsetting `APP_SIGNING` returns to unsigned releases.
Pull requests and forks never sign, and their OIDC tokens are trusted by no Azure identity.

**Not yet proven.** The tests (`build/test-publish-prerelease.ps1`) use fixture certificates and
stand-ins for `vpk` and `gh`; they show the checks refuse what they should, not that Azure signs.
The first signed release must be checked by hand (`Get-AuthenticodeSignature` on an installed
copy's files) on both architectures; its signed `Setup.exe` is not install-tested in CI, whose
self-tests run the unsigned package built from the same publish folder. And signing is not reputation: SmartScreen can still warn on
the first downloads of a new publisher until its reputation builds, so a clean PC installing
without a SmartScreen prompt (#747) has to be checked on a clean PC, not assumed.

### Starting with Windows

The installed app's first run turns on both: the host's logon task, and an HKCU `Run`
entry that starts the app with `--background` into the notification area, so toasts keep
arriving after a restart. The app needs no restart-on-failure and nothing more than
Explorer's startup list, so a `Run` entry is enough for it. Either can be turned off in
Settings, and stays off. Closing the window keeps the app in the notification area; its
menu opens the window, quits it (which leaves the host running), or offers Send feedback
(#738). Send feedback, there and at the top of Settings, opens the same review/send dialog:
a note, optional PNG screenshot, expandable "What's included" with exact redacted payload,
and an off-by-default session-turns choice naming the selected session. It says "encrypted
on this device, processed automatically"; nothing uploads until Send. Failed offers manual
Try again where permitted; Sent, TooLarge and Refused remain visible. Without a recipient
key or accepting relay it shows "Sending feedback isn't available right now" and Close only,
gathering nothing. Close cancels and clears the draft; no plaintext fallback or offline queue.
The self-test opens it from Settings and the tray (`TrayIcon.Run`, from a hidden window).

An elevated app (for example one started by an elevated installer) never starts the host
directly: the host would be elevated too, unable to type into ordinary consoles and
refusing the app once it runs normally. It starts the host only through the logon task,
which always runs it unelevated.

### agent-ha-bridge on the same machine (G4, G5)

The app writes no agent hook registrations itself. Its Settings agent rows ask the host
(`host.agents.setup`) to set up, repair or remove this profile's own Copilot CLI, Claude Code or
Codex hooks; the host writes them (`StandaloneHooks`) beside a record of what it owns
(`agent-bridge-owner.json`), so a removal takes only that. Beside agent-ha-bridge those rows are
read-only: the host is read-only and refuses setup (`AgentSetupService`, and
`StandaloneHooks.Preflight` while agent-ha-bridge is active or its directory remains), reports
the hooks as blocked, and the rows say "Read-only · this machine's bridge is older" with no verb.
The app's names, folders, pipe, task and AUMID are its own. Without hooks the host still finds Copilot
sessions (their session folders) and Claude sessions (Claude Code's own
`~/.claude/sessions/<pid>.json`), and Codex ones run with `--no-daemon`, as every launch
from this host is (the terminal holds `~/.codex/thread-writer-locks/<id>.lock`). A Codex
started the default way, through its shared app-server daemon, is found only through
agent-ha-bridge's Codex hook; and what only a hook reports is missing (a Claude question still waiting,
Claude permission prompts, Codex approvals: [host-answers.md](host-answers.md)). The host
already refuses to type into any session while agent-ha-bridge is
active for the user (G5), and offers read-only capabilities then; the app shows the
reason in a banner over the cards and on the Settings page, and nothing more. Migration is a
separate, explicit step ([migration.md](migration.md)).

## The app

**Closed-question projection** (#1329, model slice): `HistoryDraw.Rows` can opt in to
mixed response/question items with a per-session closed-record cache and the current
question's id. It retains the latest 20 records in host order, including the latest
turn on reload, and preserves each disclosure's open state. Host records never
claim who answered; only a confirmed local delivery says "You answered". Approval
messages use the existing literal, escaped rendering path. The Windows view and
closure wiring are a separate slice; this model alone does not replace the old receipt.

**Sort menu** ([issue 191](https://github.com/danswett/agent-bridge/issues/191)):
when the order file cannot be saved, the list uses Most recent and Your order is
disabled. A later successful save enables Your order again; it stays unselected
until the person chooses it. If the file could not be loaded, Your order stays
disabled until the app restarts and reads it successfully; no changes overwrite
the unread file. The menu item's tooltip distinguishes a load failure from a
save failure.

**Inline mono** ([ui.md](design/ui.md) §4.2, #215): a path, an id, a branch or a tool call on a line of text is in Slipgates Mono at that line's role's generated inline size (`AbInlineMono*`, through the app's `InlineMonoRow` and `InlineMonoMeta` styles), so its x-height is Slipgates Sans', on the role's own line height and weight; a code span in a response is scaled the same way (`AbInlineMonoScale`). Repository, machine and model names are in the text face, and separators are always text. Code standing on its own lines keeps the Code role.

**The window** ([ui.md](design/ui.md) §7, #180): Mica behind the app's own 48 px title bar, which carries the mark (its native 20 px cut, in Bridge, which is Highlight in high contrast), the product's name and a search box (Ctrl+K), beside the system caption buttons, which the app paints in its theme on the UI thread (not with the title bar's `PreferredTheme`, whose repaint from a thread-pool thread crashed the app on a high-contrast switch, #240) and leaves in the system's colours in high contrast; a compact rail of Sessions, Machines, Launch and Usage, with Settings at its foot and a 3×16 Bridge pill on the page shown; and the pages on a layer with an 8 px top-left radius. Each page has its title in the type ramp's title role. The search box finds sessions on every machine by the words of their title, repository, branch, agent or machine, titles starting with them first, then the most recently updated, whichever machine the list shows, and opens the one chosen as a toast does. The window resizes freely down to 360×600 and opens where it was left (`<profile>-window.json`, maximised too), unless that is off every screen, when it opens centred on the main display at 1280×860 or as large as the display allows. WinUI's controls that follow the system accent (accent buttons, the rail's pill, checked controls, focused fields, selected text and links) are Bridge, from the generated accent palette ([design/README.md](../design/README.md)); high contrast keeps the system's colours.
| Page | What it has | Parity source |
|---|---|---|
| Sessions | Panes by window width ([ui.md](design/ui.md) §5.2, #180), at the PWA's breakpoints: from 1280 px the list (320), the session and an inspector (336, hidden and shown from the session's header) with the delegate selected in the strip, or with none the session's Details and Tools; from 760 the list (320) and the session with Conversation, Delegates and Tools tabs; below, one column, the list or the session with Back. A divider between the list and the session, and between the session and the inspector (#297), drags, moves 16 px with Left and Right when focused, and goes back to the default on a double-click: the list 264–480, the inspector 280–560, the session never under 440, the inspector then the list giving way at a narrower window and the widths kept coming back once it widens; kept in `<profile>-panes.json` (`PaneWidths`). The session open is the selected row (`MainViewModel.Selected`), whatever opened it (a row, search, a toast, the tray, a launch), and stays open through every resize; a machine tab that hides its row closes it. **List** (§6.1): one row per live session of every machine on the account (this one's over the pipe, the others' through the relay), with machine tabs (All, then each machine) and, on the title's row, the sort menu (Your order, Most recent, Machine) and New, which opens Launch. A row is two lines: the status glyph aligned to line 1 ([ui.md](design/ui.md) §2.2: the generated glyphs, turning while working or delegating unless Windows has animations off, stopping and starting as that setting changes, the violet diamond while an agent drives), the title, semibold with the 6 px Bridge dot for unread activity or else the age, then at most two facts on one line (#214): the status's first fact in its tone's colour, and the machine once there is more than one, else the repository. Never the model, counts or pid: those are in Details. Rows keep the person's order, kept in `<profile>-order.json` (#164): a new session goes to the top once and an update never moves a row; Alt+Up/Down on a row, its menu (right-click, press and hold, Shift+F10: Move up, Move down, Pin) and a drag by the grip that shows on hover move and pin rows, with "Pinned" and "Sessions" over each group once anything is pinned; a row whose session updated since it was last open has the dot; sessions a host removed while the app ran fold into Ended · N below the rows. **Session** (§6.2, §6.4, §6.5): the title and one meta line (glyph, the whole status, machine, repository), with Pin, Details and the inspector toggle as icon buttons; the conversation at the reading measure (770 px), centred in the pane: your last message, or a prompt you didn't type (a schedule's or an agent's, `activity.userMessageFrom`, #489) as a collapsed line at the column's start in agent colour, a clock and "Scheduled prompt · #4" or the driven diamond and "Sent by an agent", two lines of it and Show prompt (a compact disclosure, as the PWA's: a chevron leading its words, pointing right shut and down open, at the label's size, opening on all of it inside a thin agent rule), a schedule's repeat folded to "same as last time"; the main agent's response (Markdown) with its age, its code blocks wrapped rather than scrolled, left to right with hidden and bidi characters and right-to-left letters drawn as escapes (#220) (an approval's card draws its whole message as one such block, exactly as written, fence markers included; nothing in it is read as Markdown, and it has no Copy; a block says "Contains hidden characters" or "Contains right-to-left text" when it does), and each with Copy, which copies what is drawn (#296), reasoning behind "Show reasoning", the current tool's glyph named for its state with the call in mono; question forms in the stream headed "Main agent asks" or the delegate's name (single and multi choice, Other, boolean, text, number, Copilot permission Approve once / Deny); and the reply box, centred under it, a card with a 2 px Bridge edge (Ctrl+Enter or the icon Send, paste an image, Attach: up to 100 MiB each in chunks over the pipe, `sessions.attach.direct`, or through the relay's blob store to another machine, `sessions.attach.blob`, or 256 KiB where neither is offered, which shrinks a larger image to fit). **Details** (the header's Details and the inspector): the rows of the one table both clients follow ([session-details.json](design/session-details.json), [ui.md](design/ui.md) §6.2, #1087), in its order, and a row with no value left out: Status (the status words only, "Not responding" without its time, which Not responding since carries; "Offline · last seen 5m ago" while the machine is away); In this state ("for 12m", not when the session is idle, and not while the machine is away); Message; Not responding since, Mail stuck (the host's stuck mailbox hold: "3 held since 12:02 (inbox not read)") and Driven by (none while the machine is away); Agent; Model; Machine; Repository; Branch and Folder (mono; the folder cut in the middle, whole in the tooltip); Started (a clock time, with the date on another day, the full timestamp in the tooltip); Updated ("2m ago"); Background; Turns ("12 turns"); Compactions ("3 compactions", not at none); Process ("pid 4312", mono); ID (mono, with a 32 px "Copy session ID" button after it, the only one in Details: it puts the id on the clipboard, reads "Copied" or "Copy failed" for a moment and raises a polite UI Automation notification, its name unchanged; `DetailCopy`, #1245); then End session with the host's two-press rule. A value wraps to as many lines as it needs, so Status, Message and Background are never cut off; only the Folder is shortened (the self-test checks none is trimmed). `DetailsTableTests` checks them against the table, as the PWA's `details-rows.test.mjs` does. **Tools** (the inspector and the Tools tab): the tool history, loaded as it comes on screen and kept current only while it is. **Delegates** (§6.3, §6.4, #229; the rules are `Attribution`, the PWA's `pwa/js/attribution.js`, case for case): from 1280 px a strip under the header, one item per delegate the main agent started (glyph, name, how long it has run and "N nested"), the selected one in Bridge, the finished folded into "N finished", and "N more delegates not listed" for what the host left out; below 1280 the Delegates tab, every delegate nested under its parent, the finished under "N finished". Every delegate name is its safe label (`DelegateLabel`, §6.3): invisible and bidi characters removed, cut to 60 characters, and "Delegate “…”" for one that reads as the main agent. A delegate opened (from the strip, the tab, a nested list or the conversation) shows in the inspector, or is pushed in the tab: its name under a fixed "Delegate" overline, and its glyph; Status, Model, Kind and ID (mono); its Task, Latest (its own response, fetched with `session.get { id, agent }` while on screen, again every 10 s while it runs) and Reasoning, collapsed; its Tools, mono, a glyph per call with how long each took; and the delegates it started. Its one action, "Ask main agent to stop it", fills the reply box with a message to the main agent naming it by its id alone ("Please stop your delegate *id*.") and sends nothing: replies only ever go to the main agent, and nothing types to a delegate ([subagents.md](design/subagents.md) §6). The conversation has the main agent's own words only, labelled "Main agent" where the host says whose they are, and one meta line per delegate (#661 D2, D3): "Started delegate *name* · 17m", becoming "Delegate *name* · ran 3m, reported back · 14m" in place once it reports back; starts within a minute share a line that names each ("Started *A* and *B*", "Started 3 delegates: *A*, *B* and 1 more", where "1 more" names the rest), every name linking to its delegate. Two or more of these lines fold behind one row, closed (#1063, the PWA's D3 fold, [ui.md](design/ui.md) §6.4): a delegate icon and a button that says how many delegates there were and how they ended ("8 delegates · 5 reported back, 1 failed"; failed and ended are counted apart, a count of none is left out), with a chevron inside the button, then "N still working" as a link of its own (a separate target; with more than one it opens the earliest started, and its name says so). The button has the name and the expanded or collapsed state (`DisclosureButton`), Enter and Space work it, and opening shows every line in place with no change to what they say or their order. It is open or closed for each session while the app runs, a session chosen again keeping it, and is never saved. A delegate's question stays in the stream as its own card, so the fold never hides it. A host that lists no delegates (Claude, Codex, an older host: status rule 8) has no strip or list, only the background agents and commands it counts, in the tab and in Details. While a machine's discovery is held, there is no banner (#1064): its Machines row says "Discovery held" once the hold has lasted two minutes, with the host's reason as the line's tooltip and accessible description ([v1-sessions.md](protocol/v1-sessions.md#discovery-held)), and a resume it holds back says "*machine* is still finding its sessions. Try Launch again in a moment." in the launch form, in secondary text. The banner that says what stops the app from its job (the host not running, refusing the app, connecting, or view only) has no close button, shows only after a 3 s grace and stays at least 10 s, and opens and closes by animating its height with the toast motion (instantly under reduced motion). Each other machine's updates (#51, [v1-update.md](protocol/v1-update.md)) are on the Machines page | PWA cards (`pwa/js/ui`), which mirror `agent-bridge-reply-card.js`; the dashboard's `install_update` and `check_updates` buttons |
| Machines | One row per machine on the account (#180, #213): this one first, then the others connected, then those offline from the relay's roster. A row has the machine icon and the name on line 1 with its status trailing it (This machine, Online, Connecting or Offline), and at most two facts on line 2: the session count, and `View only` for a host that takes no answers, replies or End session from here, with the host's reason as the facts' tooltip rather than on the row. A machine offering updates (#51) has what its app is doing and how the last update ended inside its row, with Check and Install; an offline one has when it was last seen and the two-press Forget; one connected has Show sessions, which picks it in the Sessions page's machine tabs. Its buttons share one style, in one column under the text. Check all, beside the page's title, checks every machine listed and this one | PWA machines (pwa/js/ui/views.js) |
| Launch | Start or resume a session on any machine on the account that offers it (`sessions.launch`): machine, resume, agent, workspace (a new worktree where the folder is isolated), profile, model, effort, context and permissions as that machine offers them, and a first prompt sent whole. Each press is one launch with its own request id, sent again with the same id after a lost connection, so it starts once; the outcome (started, busy with the reason, refused, failed, unconfirmed) is shown and announced to screen readers, and the new session's card opens when it arrives. Try again sends a launch that could not be sent with the same request, but only to the same host process, never to one that restarted since, and only while the host still remembers the request (9 minutes from the first send). An error from the host says the launch may still have started, and a failure says what Try again would send, since the form may have changed since. A launch the machine reports failed is sent again as a new request. A host that names no run in its hello counts each connection as a new run, so a lost launch to it is reported unconfirmed rather than sent again. What was picked on a machine is kept while it drops out and when another machine is picked. A machine's choices are fetched only while the page is open, since that is costly at the host. A machine waiting on a folder-trust question says it is busy when the page opens or its choices are reloaded. Codex is not launched without a first prompt (nor needs one for a session brought over). Where the machine takes sessions from the account's others (`sessions.transfer`), Resume also lists the ended sessions they hand on (`sessions.transfer.serve`), by machine: picking one copies it over and resumes it as a new session in the workspace picked, with a command the app signs with its own device key, as a person's device (kind `app`), for the machine the session is on ([v1-transfer.md](protocol/v1-transfer.md)); the original stays. A transfer to this machine goes to its host through the relay, as the protocol requires, not the pipe; a transfer waits up to 12 minutes for its outcome and is resent for up to 20; why the form cannot go is said beside the Launch button, apart from the last launch's outcome. A launched agent asking whether to trust its folder ([v1-launch.md](protocol/v1-launch.md#folder-trust)), listed by the machine or named in a launch's outcome (which counts only until the machine's next listing, asked for at once), is shown in full (agent, the whole folder path wrapped and selectable, the repository root it applies to, the agent's own words); where the machine allows it and has approved this app, Trust and Quit answer it with `launch.trust.answer` and a command the app signs as a person's device for that machine, question and choice, through the relay only (this machine's own host through its loopback, never the pipe). Otherwise it says to answer at the machine and why; for this machine, "Allow answering from this app" turns the setting on with this app approved. An answer that may have typed is never offered again; an error offers only that same request again. A machine that takes no launches now (agent-ha-bridge runs there) is still listed, to show such a question read-only. A launch [left waiting at a question](protocol/v1-launch.md#left-waiting-at-a-question) says so instead, names the machine and when it was asking, and cannot be answered | PWA launch view (`pwa/js/ui/launch-view.js`), agent-ha-bridge's launch card |
| Usage | Each agent's windows: percent, amber at 75 %, red at 90 %, pace against the window, "resets in" | PWA usage panel |
| Settings | Host: running, version, profile, pid, start/stop/restart, start at sign-in, log tail; relay: sign in with GitHub (device code shown in the app), machine name, connection state; this machine: approving Copilot permission prompts from other devices (`permissions.remoteApproval`), answering folder-trust questions from devices (`launch.remoteFolderTrust`, applied at once; turned on with this app approved) and which devices may (`launch.remoteFolderTrustDevices`: this app, the account's phones, browsers and apps the relay lists, and any approved that are not connected; changes from here and from the Launch page go one at a time, each made from the list the host has just then, since the host replaces the whole list; a list changed meanwhile by another app or at a terminal is refused by the host and the change made again from it, so a device revoked there stays revoked), signing Copilot in again from a device the account's device roster (#55) pins as a person's here ("Let my devices sign Copilot in on this machine", `permissions.phoneSignIn`, off by default, applied when the host restarts; it says that the machine opens a browser and copies the code while it runs; under it, only while it is on, the read-only list "Devices that can sign Copilot in" from the host's status, `signInDevices`, with no Add or Remove (ui.md §6.9, #972); [host-config.md](host-config.md#phone-sign-in)), agent-ha-bridge state; on a Microsoft Dev Box only, keeping it awake while the host runs (`devBox.keepAwake`, applied at once; [host-config.md](host-config.md#dev-box-keep-awake)), with the last pass and the next, and a failed or blocked pass (no `az login`, say), Dev Box agent settings the host cannot use, or a stand-back with Task Scheduler unreadable in red since the Dev Box may then hibernate; app: show reasoning and tools (the old Detail toggle, kept in the app since every client now gets the full activity), toasts, start the app at sign-in, version and updates | status card, `install.ps1`, `agent-ha-bridge configure` |

The Windows delegate strip reserves 20 DIPs below each item and its overflow footer:
16 for the expanded horizontal scrollbar and 4 for focus clearance
([#398](https://github.com/danswett/agent-bridge/issues/398)). The footer stays
unwrapped and untrimmed, with a trailing inset inside the scroll extent, so its
last words can be scrolled fully into view. `DelegateStripLayoutTests` guards
these XAML layout constraints without running WinUI; rendered scrollbar modes,
themes and input still need the hosted Windows app checks. The PWA is unchanged;
this is not evidence that its chip strip has the same defect.

**Toasts** (§7.2): a question raises a toast with its options as buttons and a text box
for Other or a free-text answer; anything larger (several fields, multi-select) gets Open.
An approval's toast (a permission prompt) has only Open, and a click anywhere on it opens
its question ([ui.md](design/ui.md) §7, #372): its body is plain text the OS cuts at about
300 characters, so it can't show the whole command or the escapes the card gives hidden and
bidi characters. A button on a toast an older build left in Notification Center, which may
say Approve once, only opens too: the app answers from a toast only when its arguments carry
this build's mark (the argument `v=2`: `ToastXml.AnswerVersionKey`, `ToastXml.AnswerVersion`)
and never for a question it knows is an approval. The answer goes to the host over the pipe
with a fresh request id, and a follow-up toast says what became of it. A session's toasts
share one tag, so a question replaces only its own, and a question answered anywhere
withdraws it. A question that comes back under its id saying something else, or answerable
otherwise (a host updated to refuse what it offered), quietly replaces its toast (or withdraws
it, where no toast would be raised now), and its card rebuilds its controls: nothing chosen for
what it said is kept, what was typed stays on the card, and an answer that failed to go is not
offered again ("The question changed since, so answer it again"). A finished turn raises a toast with the start of the main agent's own response, never a delegate's (it can be turned
off on its own). A click opens the app on that session, waiting for it to arrive if the
click is what started the app, with keyboard focus in it: on its question's heading if it
has one, never on an answer such as Approve once (#484), or else its reply box. Nothing is raised while the app's window is in front.
Toasts go quietly into Notification Center, without popping up, while Windows says the
person is busy (Focus Assist, presentation mode, a full-screen app). Every toast is silent
(`<audio silent="true"/>`, added where `ToastXml` closes each toast, so one put up again
under its tag is silent too): without it Windows plays its default sound, which dinged for
every question (#754). The app keeps running in the notification area when its window
closes, so toasts keep coming.

**Progress and timing marks** (#600, [ui.md](design/ui.md) §6.4, §6.5 and §9, as the owner
decided them on #617 and revised to "quiet unless something's wrong"): an answer or a reply to a
host whose hello offers `sessions.progress` asks for it (`"progress": true`), and follows the
host's progress frames before the outcome (`Deliveries`, `Delivery.Stage`; `Receipt` in
App.Core). The normal path is quiet: Send's ring (an answer's: the button's) is all that shows
it goes, whatever stage the host reports; once delivered, Send cross-fades from the ring to the
check for about a second (`ReceiptTiming.SendCheckHold`) and back to its arrow (`CheckGlyph`: the
`check` icon's geometry as a stroked Path in the button's own ink, never Segoe's CheckMark). A single-choice question sends on a tap, so the tapped option is the
control that sent it: it keeps full opacity with the ring, then the check, at its trailing edge,
while the other options are disabled. After a stale or unconfirmed outcome the tapped option stays
pressed (marked ✓) and the others disabled, since the answer may have been typed and a prompt gets
one attempt; only busy or refused enables them all again, none pressed. A failed answer's Send again
resends the same request. Send, too, keeps its look while it shows its
ring or check, doing nothing until it can send. An
answer's card then says "You answered · *value*" in text2 (a tap's option, free text's first
line cut to about 40 characters, nothing for a form of several fields). There is no badge and no
"Delivered" line. Any other outcome returns Send to rest at once and says why on the line. A
failed or refused answer delivery keeps its existing red receipt on the session card after the
question closes, including an outcome arriving after closure, while no question is live (#2212).
A new question or the same question returning clears that card receipt. A typed unsent answer is
still kept when the question closes, without suppressing its receipt. Stale and offline still
become the brief neutral "No longer waiting" line, and busy still clears; delivery, retry, toast
and closed-question history behavior is unchanged. A stage only moves forward, across resends
of the same request; an older host is asked for
nothing, reports no stage, and is otherwise the same. The line under the box (and an answer's
status line) has words, in text2 and with nothing beside them, only when something needs
saying: "Still sending…" after 3 s with nothing heard (and for a resend), "Sent · still waiting
on *machine*" after 5 s, "Passed to the agent · not picked up yet" after 10 s (Up next never
stalls); a resend that meets the first copy in flight keeps its stage and adds "· still being
delivered"; one held while the host isn't connected says "Waiting for *machine* · it goes when
*machine* is back", with Send's ring standing still in text3 (`ReceiptTiming` holds the
thresholds). The line is a live region that hears every stage, quiet ones included:
nothing for the first 400 ms, then the furthest stage reached ("Sending reply", "Reply sent",
"Reply passed to the agent", "Reply up next, after the agent's current step"), each said once,
at most one a second (the later of two), and the outcome always ("Reply delivered", "Answer
delivered. You answered *value*"); a failure, a refusal or a question changed since is said
assertively, since the person must act on it (ui.md §9.1 A6), everything else politely. Between announcements the line is
named by its words, so it never reads as an earlier state. The timing and what was said are kept
by request, so the question's line and the card's receipt after the question has gone share
them, for as long as any receipt shows the request. Past 50 kept, the oldest that no receipt
shows and that is no longer on its way goes; past 100, an unshown one still on its way goes too. From Send the
line keeps the room the longest outcome needs (`ReceiptWords.Room`, laid out unseen under it:
two lines at phone width, one on a wide window) until the box is next typed in, so neither an
exception, the check nor Send's return to rest moves what is below. Each answer and reply also writes one
line to `app.log` when it has its outcome: the request's first 8 hex digits (as the host's log
names it), the outcome (one the protocol names, otherwise `other`), each mark in ms from the tap
(`sent` once the request is handed to the channel, a resend's `sent 2`, `received`, `typed` or `queued`,
`result`), and the host's `typed`, `recorded` and `confirmed` timings (ms from its receipt), for
example
`reply 1a2b3c4d delivered: sent 3 ms, received 41 ms, typed 388 ms, result 1402 ms; host: typed 352 ms, recorded 1190 ms, confirmed 1361 ms`.
Nothing of it is sent anywhere. The demo host offers progress too.

The activator is the app's own (`INotificationActivationCallback` in an HKCU
`LocalServer32` registration, S3 finding 1, without the toolkit S3 used), under the AUMID
Velopack gives the app's shortcuts (`velopack.AgentBridgeApp`). It is registered with COM
before XAML starts, so a click that starts the app is held until the app is ready, and is
removed by Velopack's uninstall hook. A click on an answer button answers through the pipe
without opening a window. Only the installed app registers anything: a development copy,
another `--profile` and the demo show no toasts and write nothing to the registry.

**The product's name and art** (#537): every place the app, the host and its launcher name
the product, Slipgates, or the host service ("the Slipgates host"), reads it from `Product`
(`AgentBridge.Protocol`), whose name is the brand token's (`DesignBrand`, generated from
`design/tokens.json` `brand`; [brand.md](design/brand.md) §2):
the window and title bar, the tray's tooltip (`MainViewModel.TrayTip`) and menu, the toasts'
sender (the AUMID's `DisplayName`, not the AUMID) and default title, the update toast, the
device name other devices see, the logon task's description and the host's messages. The exe's
`Product` and `AssemblyTitle`, its icon and the toast icon are named once in the app's project
(`Product`, `AppIconFile`, `AppLogoFile`); `build/app-channels.ps1` reads them for the
installer's title and icon and the releases' titles, and the app's code reads the files from
`AppAssets`. The host's executables carry the name too, as "Slipgates host" and so on, in
Task Manager and their properties; their file names stay. The title bar draws the mark's
native 20 px cut (`AbIconMark20`). `AppBrandTests` holds these together and fails on copy that names the product by
hand. Identifiers that contain the name (the AUMID, the pack id, exe names, paths, the pipe,
HA ids and names) are not the name and stay (#541).

**Demo** (`AgentBridge.exe --demo`): the app with a pretend host of its own, serving the
protocol's example sessions on a private pipe and answering every op as a cooperative
host would, and a second pretend host ("Build server") that the app reaches as it would
another machine through the relay. For trying the app without agents, for screenshots, and for CI. It never
reaches the real host or its profile. Its Settings agents move as a real host's readiness does
after a setup, without writing anything: a setup that completes leaves the agent set up and not
tested yet (no Set up beside "Hooks registered…"), and a removal leaves it to set up again.

## Installed self-test exit-cause diagnostics

The existing self-test wrapper redirects only the app process's stderr to
`app.stderr.log` and records its PID, actual exit code, failure state, stderr and
capture errors in `app-exit-cause.json`, beside the existing result and artifacts.
On failure it also prints and records Application Error, .NET Runtime or Windows
Error Reporting entries in the launch-time window only when their faulting/emitting
PID and executable name identify that app, not Setup or the host. An entry without
that process attribution is not evidence of this app's cause. Event timestamps are
Pacific. Missing stderr, absent matching events and query/read failures remain
explicit evidence gaps for a crash; no event or cause is manufactured. A self-test that
finishes and fails checks makes the app exit normally with code 1: it leaves no stderr and
no event, and its cause is the failed checks the app wrote to `result.json`, which the
wrapper copies into `app-exit-cause.json` as `failedChecks`. No event found is then not a
capture error (win-arm64, main 62c35b0a).
When the app also wrote its bottom-bounce trace (`result.history-bottom-bounce.json`, beside the
result), the wrapper prints a bounded summary of it and keeps it in `app-exit-cause.json` as
`bounceTrace`: the frames sampled, the first one whose surface was not a valid one to judge a
bounce on, which validity terms it failed (the native Quality command
`app-self-test-trace-summary --path FILE`), and the first and
last few frames. Four checks read that one sticky latch; this names its frame and term, and
changes no assertion. The clear-button check's message says how long its hold lasted.
The runner builds the Quality tool on failure before reading the optional trace; a tool failure
is a warning and cannot replace the app's original failure. The command also accepts
`--head N` and `--tail N` (defaults 12 and 6) for independent diagnostic windows.

The installer job adds one behavioral assertion against that actual wrapper
evidence: a failed self-test must have stderr, its exit code and an app-process
event message, or exit code 1 with its failed checks, and no capture errors. A missing
evidence file is reported as a capture failure, not behavioral RED. A passing app is not
RED either. The original self-test failure still fails the job even when cause evidence
is complete. These diagnostics change no app behavior and establish no root cause; only
Quality-ordered hosted execution can establish actual RED. The one self-test check that
failed on win-arm64 (main 62c35b0a, the text box's clear button) now settles unrelated
layout before the button appears and keeps its short look after it (`HoldProbe`), so a hold
the button itself arms still fails; that is a fix for that check, not for the x64 failure.
It still held on win-arm64 with the guard armed just after focus, so focus is now its own
settled act with a measured line of its own, the button is brought by setting the text, and a
held look says what armed the guard and what moved (`HoldProbe.Cause`). The bottom-bounce
checks no longer fail on one blank sample (#4301): they report the worst run of blank frames
while scrolling and the total blank time, and fail past 100 ms in one run, past 250 ms in
all, or on a blank view once nothing moves (`BlankRun`). Both bounds apply on every
architecture: x64 used to fail on one blank sample, and that strictness is deliberately
given up for a measured bound. A blank that begins and ends inside one gap between samples
is not seen by this check. The self-test's result, measured lines included, is printed to
the job log on every run, passing or not (`build/app-self-test.ps1`).
The reported x64 failure is intermittent: one green run is neither a reproduced
failure nor proof that it is fixed. Cause capture must come from a failing run.

## Deferred, explicitly

* **Pairing and a Devices page**: the account's other devices are trusted by signing in to
  it, as everywhere else for now.
* **Cancelling a large attachment** part way. The PWA has a Cancel while a file uploads; the
  app has none yet, over the pipe or through the blob store.
* **Migrate and Roll back on the Settings page** (WinUI slice 2). Both exist in the host
  (`agent-bridge-host migrate` / `rollback`, [migration.md](migration.md)); the page needs
  to show the dry run's report, confirm, and show the result, and it cannot be reached through
  the relay.
* Turning code signing on: the owner's Azure Artifact Signing account, identity validation
  and the `signing` environment (Signing, above).
* The first-run wizard's agent detection and winget installs.

## Testing

* `tests/AgentBridge.Local.Tests`: framing, the server and client over a real pipe (or
  Unix socket), and refusals.
* `tests/AgentBridge.Host.Tests/LocalApiTests.cs`: the real host's handler over the pipe,
  `SessionService` with fixture sessions (the same snapshot and ops the relay tests
  check), the management ops, and that the relay never dispatches them.
* `tests/AgentBridge.App.Tests`: view models (the window's list, rows and panes at every width,
  the session open, forms, reply, End session, usage, settings), other machines (`FleetTests`: cards, answers and toasts per
  machine, the picker, machines coming and going, usage merged; `LaunchTests`: the Launch
  page's choices, every setting and the whole prompt sent, resume, Codex's first prompt,
  busy, failed and Try again, a lost response sent again with the same request, no approved folder,
  profile and context, and a launch on another machine, including one whose machine leaves or drops out; and the app reaching another
  host through the in-process relay with the host's account), toast plans and activation handling, background updates (`AutoUpdaterTests`: a release downloaded and waiting for Restart to update, a device's Install waiting for the sessions however long that takes, a read-only host beside agent-ha-bridge updating like any other, the other profiles it never stops, a lost link made again, "Needs you" past six hours, and the rate-limit hold), host lifecycle (`HostManagerTests`: failed-install recovery and its Quit bound) with a
  fake task scheduler and launcher, the Markdown model and the demo host. Platform-neutral,
  so they run on Linux too.
* CI (`app-pack` jobs, one for x64 on `windows-latest` and one for Arm64 on `windows-11-arm`) runs on
  `main` always, and on a pull request only when it changes the app, its packaging inputs or the
  projects `pack-app.ps1` publishes (`app-package` and `app-package-host` in the quality catalog).
  Each runs
  `build/pack-app.ps1 -Runtime <win-x64|win-arm64>`: publishes the app, host, launcher, injector
  and hook into one folder for that architecture, checks for the app's `.pri`, the executables
  (each built for that machine) and the bundled Slipgates Sans
  and Slipgates Mono collections with their licences (`Assets\Fonts`; licensed separately under SIL OFL 1.1, not this project's AGPL), and packs it
  with `vpk` into that architecture's channel, with a delta from the latest release. The dependent `app` job starts the published
  app with `--self-test`, which runs the demo (on CI, on a screen made 1600×1000 or more for the pass, as a
  window is never wider than its screen), finds the rows by automation id, checks each row's two lines, opens sessions from
  the list and answers a
  question on each machine by invoking its button's automation peer, checks the generated
  design resources in every theme, draws every glyph and icon, checks the status words' colours on rows and in the header and the tool glyph's name and that words and glyphs follow a theme flip, measures inline mono's x-height against the text face's in each ramp role (within 1 px, #215), checks every weight and style of both bundled fonts is a real face (DirectWrite reports no simulation, and bold and italic text is as wide as the real face draws it, #544), sets code in the bundled
  font, narrows the list with the machine tabs, resizes the window across the breakpoints (three panes at 1440, two with
  tabs at 1000, one column at 400×900, Back, and the session open kept through each), drags the panes' dividers, moves them with
  the arrow keys and sets them through their automation peers, and checks the session keeps its narrowest and no pane leaves the
  page at 1300, 1000 and 800 px, the widths come back at 1440, and resetting them gives the defaults (#297), adds three machines with long names and checks every machine is a tab or under More with nothing past the pane's edge at the narrowest list, at 1000 and at 400 px, More's menu names each with its state and says so while open when one goes offline, and one chosen there becomes a selected tab, its name cut short and named in full (#290), launches a session from the Launch page
  and waits for its row, then checks your message in it and in the session with delegates is at the right of the conversation's column, at most 85% of it, and the column and the reply box at the same measure, centred in the pane with its scroll bar at the pane's edge, at 1440, 1200 and 400 px (#255, #294), and still centred while the list's divider is dragged,
  sends a session a scheduled prompt and checks it is a line at the column's start, not your bubble, with a clock and "Scheduled prompt · #4" in agent colour, two lines of it and Show prompt (compact: a chevron pointing right before its words, at the label's size, as wide as they are; a control Tab reaches, named "Scheduled prompt 4, Show prompt" and heard as collapsed), which opens, its chevron turned down, on all of it inside a thin agent rule; then its repeat folded to "same as last time", an agent's prompt with the driven diamond, and your bubble back for your own (#489),
  checks Codex on the other machine is not launched without a prompt, checks Settings' agent rows (#678: each button named for its agent with an id of its own, one verb per hooks' state and none for an agent set up and not tested yet, and a setup made through its button and confirmation, named for the agent with Cancel the default, raised for Narrator as it starts and ends, named for its agent, a superseded raise skipped, its result on its own row as a polite live region, a failure in Danger, pictured in Light, Dark and high contrast, and a failure already drawn repainted in high contrast's Danger text when it comes on, then the rows the app can't act on, each saying why with no raw text and nothing that can't work, pictured in Light, Dark and high contrast as `settings-agents-cant-act.*.png`: Read-only with Install CLI hidden, a failed installation and an unreadable hook ownership by their reasons, and Can't check), checks the shell (the 48 px title bar, the
  search box finding and opening another machine's session, the rail and its Bridge pill, the layer's radius, an
  accent button in Bridge, the caption buttons in the app's theme, the 360×600 minimum), checks the Machines page's rows (#213), draws every page, the Sessions page in three panes with the inspector, in Light and
  Dark and, on CI, turns Windows' high contrast on to draw every page again and check that every role and surface is a
  system colour and the caption buttons the system's, then turns it back off and checks the caption buttons come back in the app's theme, and saves a picture
  of each page. Whole-window pictures capture the window's composed client, including Mica,
  rather than only the XAML tree: a translucent page layer without its backdrop otherwise
  becomes light in a PNG viewer (#785). Isolated-control pictures still use XAML rendering.
  Before native capture, two distinct XAML rendering ticks and another UI dispatcher turn
  let a preceding update cycle finish even when the page is already idle; the self-test
  fails if that frame barrier cannot complete within 10 seconds.
  The independent F24 canary restores focus with bring-into-view held on the focused
  control (or a link's visual parent), below its scroller, through the next captured
  frame; a window-root handler is too late to prevent scrolling. Missing-key diagnostics
  retain the target sampled before each press, including a posted fallback
  ([input-path follow-up](https://github.com/danswett/agent-bridge/issues/2540)).
  The dark page pass reopens each output PNG and checks a page-background pixel is opaque
  and no lighter, in sRGB relative luminance, than the platform's dark layer token's straight
  colour (the upper bound for that layer over dark Mica). Encoded white and transparent
  regression samples exercise that guard too; missing, blank or failed window captures fail
  the self-test. No capture-only page fill or bitmap recolouring is applied.
  The #1767 budget opens 500 retained realistic Markdown turns and records native queued Page Up
  receipt and movement: both under 200 ms. During older drawing, queued keys and frames stay under
  200 ms, reader content within 1.5 DIP, and blocks unselected. Client drawing only, not host reads
  or physical input. Run published `AgentBridge.exe --self-test-history-scroll <result.json>`;
  normal `--self-test` includes it on both Windows CI architectures.
  The regular `--self-test` also records the existing Latest history-scroll checks in
  `latestTiming`: section `begin`/`end` entries and each `check`, including failed steps,
  with `Seconds` since the previous check (or the section's duration for `end`),
  `SectionSeconds` and `SelfTestSeconds` from monotonic elapsed time. The same entries
  go to the app log; a missing check record fails the self-test. This is fixture-only,
  read-only timing evidence, not a performance threshold or a change to scrolling/input.
  The sign-in row captures run `CheckSignInRowTypography` in Light, Dark and CI high contrast:
  the status run alone uses proportional figures for words-only text, fixing the bundled face's
  wide tabular hyphen (#903); any digit keeps the whole run tabular. The check measures the drawn
  hyphen against proportional text in the same face, size and tracking, checks a mixed words/count
  status and equal count-column widths for 1 and 8, and reuses a counted row for sign-in. Other
  metadata and the changing age remain tabular; the bundled font and shared type ramp are unchanged.
  Its progress gallery (#600, ui.md §6.5) puts a reply and an answer through each receipt state against the demo host, which holds a request or picks its outcome for the gallery's sessions (`DemoHost.Script`): Send's ring in the quiet window, Still sending…, Send's check, a failed reply with Send again, a tapped option's ring, unconfirmed and stale (the tapped option pressed, and heard as pressed through its Toggle pattern, the rest disabled), busy and refused (every option again), and You answered for a tap, free text and a form. It checks each and saves `result.progress.<state>.<pass>.png` in light, dark, at the narrowest window and in high contrast. A reply's receipt line on screen as high contrast turns on must turn to the window's text without being bound again: receipt lines and Send's held ring repaint on a theme or system colour change.
  Its Launch gallery (#7717, ui.md §6.15) draws the Launch page's approved states on the second demo machine in Light and Dark: More options closed with a choice that differs from the default named beside it (`.launch-more-closed`), open at Resume with that line gone (`.launch-more-open`), and a launch refused, busy and unconfirmed (`.launch-refused`, `.launch-busy`, `.launch-unconfirmed`), each from a real request whose outcome the demo host scripts (`DemoHost.NextLaunch`, used once). It checks each line is drawn before it saves `result.launch-<state>.<theme>.png`. Started is `.launched.png`. An offline machine's disabled entry is checked in the list but not drawn: it is in the machine list's popup, which the window's capture leaves out.
  Last, it measures a live resize (#765): it resizes the window a step a frame, 8 px at a time, from 1560 px to
  400 and back, and keeps every interval between the UI thread's frames (`CompositionTarget.Rendering`) by the window's width
  class, once with the demo's own sessions and once with a window as heavy as a real one (16 more sessions, a conversation of
  over 200 items, 50 tool rows and a strip of 20 delegates, the finished ones unfolded), and writes p50, p95, the longest and how many frames went over
  16.7 and 33 ms into the result's `resize` and `result.resize.json`, the p95 in each width class in its log line, with a picture of where the drag ended. Through the heavy drag it checks that no piece of a flowing line is measured again (`FlowPanel`; the result's `flowLinesAtNewWidth` and `flowPiecesMeasuredAgain`): the conversation's delegate lines are in the list's footer, laid out at every new width even off screen, and a piece that fits its line is measured once, unconstrained, so only one wider than its line is measured at each width. Before the heavy drag it scrolls a block in the middle of the response to the top of the conversation and pictures the conversation (`result.resize.before.png`); after it, it checks that block is where it was in the layout (its top against the viewport within 0.5 DIP, the proof) and pictures it again (`result.resize.after.png`), which must be drawn alike across the reading column: no more than 4 pixels more than 8 apart in a channel, and none more than 96 apart (`PictureDifference`). So a renderer's noise between two renders (a single speck of a card's fill by its rounded corner, or an anti-aliased edge) doesn't count, while a block moved by a pixel, which differs along every edge of its text, does; the log gives the count and the largest difference either way. It then presses Page Down and Down for real on a link in the conversation (`SendInput` with the window in the foreground, else posted to the window with keyboard focus, as the keyboard sends them; the result's `keysPressedBy` says which) and checks the text scrolled with focus where it was and nothing selected; that Tab from the last link or Copy button drawn goes to the first in the next block with one, which it realises (the move made with `FocusManager.TryMoveFocus`, as Tab makes it, not an injected key), that Tab pressed for real onto the Copy button of a code block laid out across the conversation's bottom edge brings the block's start to the leading edge, and onto one wholly in view moves nothing (the result's `tabInViewProblem`), that Shift+Tab pressed for real onto the Copy button of a code block wholly in view, its top 3 DIP below the view's, where the focus manager's 20 DIP padding round a control would scroll it, move nothing (within 0.5 DIP; the result's `tabNearEdgeProblem`), that Tab pressed for real onto the first link of a block taller than the view (a quoted log of 44 lines just before the run of linked paragraphs) brings its start to the leading edge (within 1.5 DIP), and Shift+Tab onto its last link brings that link wholly into view (within 1.5 DIP) at the nearest edge, no further than WinUI's 20 DIP margin past it, the block's start above the view (the result's `tallTabProblem`), and that Tab, pressed for real (`SendInput`, else posted; the result's `linkTabPressedBy` says which) on the last link of the last block the list has realised, goes to the first link of the next block, which it hadn't, and brings that block in at the leading edge numbered in its set, each block found from its link (a link is a text element in its block's text, not a control; the heavy response ends with a run of 110 short linked paragraphs, more than twice the most the list was seen to realise from a view's top, so with the run's first block at the top of the view the last block realised and the next both fall in it wherever the list stops; the check fails with "setup: ..." rather than skips if they don't); that no block's container is a tab stop, selected, filled or drawn with chrome or a focus visual; that the last block, off screen and named as no other block is, is found by its name and brought into view through the peer the search found; and that a screen reader is given every block as a list item numbered 1 to N in a set of N, with the header and footer outside it. WinUI numbers an item only once it is realised, so the check walks the items as a screen reader does: the list's ItemContainer pattern finds each next item (`FindItemByProperty` with no property), and one not yet realised is realised through its VirtualizedItem pattern (`Realize`) before its numbers are read, none of them -1 (the result's `listRealisedByPeer` counts the realised ones, `listWalkSeconds` the walk). A capture of your message and its three-block reply is also taken in high contrast at 1440, 1200 and 400 (`result.yours.<width>.highcontrast.png`), beside the light and dark ones. The frame times are a report, not a
  bar: the runners draw in software, so they fail it only when it could not measure: when a sweep never reached all three width classes. The two sweeps share 30 s, a hang guard that keeps the self-test well inside its 360 s (180 s until #800's sign-in captures: the banner, the sheet and a Needs sign-in row in every state they can be in, in Light, Dark and high contrast; then 300 s until #600's progress gallery); a sweep cut short by it is reported (`lightFinished`, `heavyFinished` and the log), not failed. `build/app-self-test.ps1` runs it; when the app ends with anything but 0, or leaves a check unfinished (the result's `unfinished`, even with 0), it fails and prints the exit code as an NTSTATUS, the check it was in, the end of the app's log and the crash Windows recorded, faulting module and offset (#240). On CI it also has Windows Error Reporting keep a minidump of a crash beside the logs, and prints the crashing thread's stack from it with the runner's `cdb` (#242): for a fail fast the event names no module.
  The `app-installer` job (#1766) downloads `app-pack`'s unsigned package and notices for
  the same run, commit, version and architecture. Missing or foreign identity, notices or
  release bytes fail before Setup runs; there is no second pack or cross-run fallback.
  It runs that `Setup.exe` silently on the throwaway runner,
  checks the installed copy's channel and that its executables and `Update.exe` are for that
  machine, and runs the same self-test from the installed copy, in parallel with `app`'s published-copy
  self-test. Both checks and `app-pack` must pass `app-gate` before publishing. The `app-pack` job dry-runs publishing
  the package (`build/publish-prerelease.ps1
  -DryRun`) and uploads `Setup.exe` and the packages as an artifact, which the `publish` job
  publishes for a push to main.
  The installer's offline evidence gate is now native:
  `dotnet tools\AgentBridge.Quality\bin\Release\net10.0\agent-bridge-quality.dll app-self-test-cause --evidence FILE`.
  It accepts a pass, or a failed run with either stderr plus a matching app-process event and
  exit code, or exit code 1 plus failed checks; any capture error leaves an evidence gap.
  It never reruns the app, and a captured cause still requires review. The installer job
  builds Quality with normal NuGet restore; shipping jobs still do not restore Actions caches.
  Retiring the production `build/app-self-test.ps1` runner and its parser coverage is a
  separate follow-up; this slice retires only `build/test-app-self-test-cause.ps1`.
* Distribution notices (#744): `build/app-notices.ps1` copies the project's `LICENSE` verbatim
  to `LICENSE.txt`, creates `SOURCE.txt` with exact-commit source/archive/build/install links,
  and bundles restored, version-specific NuGet licence/copyright/notice files under
  `ThirdPartyNotices/packages/`, indexed by `THIRD-PARTY-NOTICES.txt`. Its hashed manifest binds
  those files, including the existing font OFLs, to the build version, architecture and commit.
  Dependency identities come from the published `.deps.json` files, not a global cache sweep.
  Missing package metadata, declared licence files or all notice material fails packing.
  An expression-only package with no notice files may use reviewed, offline material in
  `build/notices/<lowercase-id>/<version>/`: `provenance.json` must match its exact package
  identity, declared SPDX expression and repository URL/commit, the restored `.nupkg` SHA-512,
  and the upstream notice's SHA-256. The notice and provenance are bundled verbatim and hashed;
  no network lookup or SPDX-only fallback is allowed. Markdig 0.43.0 (BSD-2-Clause) and
  Velopack 1.2.161 (MIT) supply their upstream notices this way. When the package declares its
  git repository but no commit, provenance pins the reviewed commit itself, with
  `repositoryCommitEvidence` (a URL in that repository) and a notice source under
  `<repositoryUrl>/blob/<commit>/`; archive and notice hashes stay mandatory. Optional
  `additionalNotices` (`file`, `sourceUrl`, `sha256`) bundle further pinned upstream notices the
  licence requires, such as an Apache-2.0 `NOTICE`. The SQLitePCLRaw 2.1.14 packages
  (Apache-2.0, built from the untagged `maint_21` commit `a8975063`) supply `LICENSE.TXT` and
  `NOTICE.TXT` this way. A package declaring only a
  licence URL may instead pin the material obtained through that exact declared URL:
  provenance must match the package's
  licence URL and copyright, its notice source must be that URL, and both archive and notice
  hashes are still mandatory. Microsoft.Windows.SDK.NET.Ref 10.0.22621.57 supplies the
  Microsoft SDK's verbatim RTF terms this way, recording the resolved source URL without
  inventing an SPDX expression or a repository commit. Its licence remains UNKNOWN in SBOM
  enrichment rather than being relabelled as an open-source licence.
  Different versions, unreviewed packages or changed material
  fail closed; this does not assert licence compatibility or invitation clearance.
  A pack-only signing operation verifies this bundle without regenerating it or requiring
  restored packages on the credential-bearing signer.
  CI checks the actual portable and full-package entries, and the silently installed copy,
  byte-for-byte against the notice inventory. Distribution evidence is validated locally
  in the job by `build/app-notices.ps1`; a mismatch still fails the job. The local
  `installed/distribution-evidence.json` records the installer and archive SHA-256 values,
  exact archive file lists, installed file hashes and source identity, but is no longer published.
  The hosted `app-installer-self-test-<runtime>` artifact contains `attempt-1.json`,
  reconstructed by native `stage-ci-diagnostics` with typed `failed`, `exitCode`,
  `failedCheckCount` and `resultPresent` fields, not the raw self-test or distribution evidence.
  When the self-test drew the Launch page gallery (#7717), `gallery-1/` also carries those demo-host
  pictures: only the ten allowlisted `result.launch-<state>.<light|dark>.png` names, each a plain
  file with a PNG signature and at most 8 MiB, copied byte-for-byte; anything else is refused.
  The native Quality tool's `app-ci-sbom`
  command scans the existing publish folder with Trivy (no PowerShell child), validates its
  notice manifest, paths and SHA-256 inventory, then adds package-declared
  SPDX expressions or verbatim declared licence-file text where present, and the project's
  verbatim AGPL text for its published project entries; it retains existing fields and warns
  rather than inventing a licence for an unmatched component.
  These checks are packaging evidence, not compatibility certification, an exhaustive native
  redistribution audit, or invitation clearance. The final candidate still needs Compliance's
  actual redistributed-file/terms and corresponding-source disposition. In particular, CI's
  installed proof is of its unsigned installer; it must not be relabelled as proof of the
  subsequently signed installer described in **Signing** above.
* The `product` job runs the tests on Linux, Windows x64 and Windows on Arm, including the
  NativeAOT injector typing into a real console and the NativeAOT hook, each built for the
  runner's own architecture.
* `build/test-publish-prerelease.ps1` (the `product` job, on Windows): publishing and pruning,
  refusing a dev build, a release missing an architecture or a package in another
  architecture's channel, x64's channel and asset names unchanged, and the delta base, channel
  and build identity `pack-app.ps1` gives the package, against stand-ins for gh, vpk and dotnet.
* Live checks run by the coordinator on a disposable VM (the checklist in the pull
  request).

To build and try it locally (nothing is installed or registered):

```powershell
pwsh build/pack-app.ps1 -Version 0.1.0 -NoPack
out\app\publish\AgentBridge.exe --demo
```

On Windows on Arm, `-Runtime win-arm64` builds the Arm64 copy into `out\app-arm64` instead.
