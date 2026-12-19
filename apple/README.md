<a id="agent-bridge--native-apple-clients"></a>

# Slipgates — native Apple clients

Swift 6 protocol and state libraries, with SwiftUI apps for macOS 15+, iOS 18+
and iPadOS 18+.

## Run

Install Xcode, XcodeGen and SwiftFormat (`brew install xcodegen swiftformat`):

```sh
xcodegen generate
open AgentBridgeApple.xcodeproj
```

Select **AgentBridgeMac** or **AgentBridgeMobile**. Choose a signing team for
physical devices. `project.yml` is authoritative; generated projects are ignored.

The Mac app observes an already-running host's `default` profile. Change the
profile in **Connection Settings**. Sign in with the same GitHub account as your
hosts to connect remote machines on any Apple platform. The default relay is the
one used by the Windows app. Custom relays require HTTPS; authentication and blob
HTTP requests refuse redirects. Tokens and device keys are scoped to the relay
and GitHub account and stored in this installation's Keychain.

The app does not install, restart, migrate or reconfigure a local host. Mac/Linux
hosts currently advertise read-only session capabilities. Actions work only when
the connected host offers them, such as a capable remote Windows host.

## Workflows

- Local and encrypted remote fleet feeds; reconnect, snapshots and sequence-gap
  recovery; usage/update snapshots and events retain wire order during recovery
  and manual refresh; explicit offline state and canonical local/remote identity.
- On iPhone and iPad, brief interruptions such as permission prompts keep the
  connection and staged files. Returning from the background reconnects once.
- Global search, Needs You, pins, persistent manual/recent/machine order, unread
  state, recently ended sessions, Markdown, reasoning and recent tools. Delegate
  details show task/latest text, reasoning, tool durations, nesting and finished
  groups; a stop request prepares an ID-only reply without sending it.
- Both approval views show the literal message, including Markdown fences.
  Hidden characters and right-to-left text appear as escapes. A CRLF still
  triggers the hidden-character warning. PowerShell look-alikes stay visible.
  The warnings also recognize characters already escaped by the host. The
  card keeps each escape as written and flags an absent approval message.
- Structured questions/approvals, replies and two-step stop. An uncertain action
  stays bound to its original UUID and host process. Reconnect never resends it.
  If a session or launch request can no longer be retried safely, check what
  happened before choosing Dismiss Receipt. This unlocks new actions without
  cancelling or repeating the original one. End Session has a separate receipt.
  Queued replies report acceptance by the host or inbox. A queued or delivered
  composer reply removes only its sent prefix once, preserving later edits.
  Unconfirmed replies keep the draft and ask before repeating the same text.
  Question answers and notification replies have separate draft state. Replies
  check the complete encoded 48 KiB request budget before delivery; answers also
  check the host's 16 KiB budget using its pinned .NET 10 JSON escaping rules.
- Session rows and details show sign-in, failed turns and unresponsive agents.
  Finished notices are silent and respect the host’s notification class and
  attention state. Older hosts retain the existing completion checks.
- Files, PhotosPicker and Mac image paste, resizing when needed, removable staged
  attachments, bounded chunk uploads and encrypted blob uploads up to host limits.
- Host-provided launch/resume choices, signed full-disclosure folder-trust answers,
  and signed copy-and-resume between remote machines. Local targets use an
  authenticated relay connection for signed operations.
- Usage and machine updates, confirmed offline-machine Forget, account-scoped
  usage retention, opt-in notifications, quiet/private previews, a Mac menu,
  local host diagnostics and an explicit Open at Login preference. Notification
  answer/reply actions revalidate the current question, account and live connection,
  then show a delivery receipt. Stale actions never queue a later send.
  Reconnecting skips questions already announced in this account. If a connection
  drops during the check before sending, expand **Review unsent response** to
  read or copy your input. Nothing is resent automatically. Tapping a notification
  for an unavailable session shows a message and leaves the selection alone.

**Explore Sample Sessions** is offline and clearly labelled. `--sample-sessions`
is the equivalent launch argument. Debug builds also support `--ui-fixture` for
interactive, simulated answer/reply/stop/launch receipts. That fixture opens no
socket, starts no process and types no keys into agents. Never use it as evidence
of a live host connection.

## Request and snapshot timeouts

A timed-out request leaves other work on the channel intact. The client drops
one late response per timed-out request (up to 256 outstanding late responses)
and never replays the request. Setup still requires a valid greeting and session
subscription. Two consecutive missed background greetings on a live connection
trigger recovery. Each new session in a snapshot renews its 15-second inactivity
deadline. Partial snapshots never replace the last synchronized list.

## Verify

```sh
bash scripts/verify.sh
```

This runs all protocol/state tests, SwiftFormat lint and unsigned macOS/iOS
Simulator builds. Tests cover upstream Noise/command/blob vectors, malicious
frames, response ordering, cancellation, final socket data, reconnect races,
mutation identity, attachments, cache isolation and delayed account transitions.
Fixtures use disposable sockets, files and in-memory peers, never installed
profiles or live agents.

Validated locally with Xcode 27.2 / Swift 6.4.2. The Mac UI was exercised through
accessibility against the isolated fixture; iPhone/iPad layouts are checked in
simulators. Unsigned builds do not establish release signing or Keychain/device
entitlement readiness. Real relay/.NET-host interoperability, OS notification
permission/delivery, minimum-OS devices and VoiceOver still need acceptance tests.

## Local development scope

The current delivery target is local development builds only. App Store/TestFlight,
notarization, signed installers and release update channels are deferred by choice.


See [`docs/apple-parity.md`](../docs/apple-parity.md). iOS notifications currently
operate while the app is open; background APNs needs provider and entitlement
integration. Mac self-updates, host installation and the missing Mac host action backends remain
separate platform work. Native login-item registration still needs OS acceptance. The Windows
Task Scheduler/registry/Velopack implementations are not Apple platform APIs.

## Checking the Slipgates branding

After building both targets, run `bash apple/scripts/verify-brand.sh <Mac.app> <Simulator.app>` from the repository root. The check compares installed display names with the design token and checks bundle identifiers and icons. Inspect the Mac menu in light and dark mode with zero and twelve pending requests. Check the default, dark and tinted app icons on iPhone and iPad.
