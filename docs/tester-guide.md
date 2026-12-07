# Trying Slipgates: first-draft tester guide

This draft walks you from a Windows install to a session on your phone.
It is not a launch announcement. Beta invitations remain on hold; use this guide
only within an explicitly invited or approved test.

Setup capabilities here describe [main at 30cfbfd64](https://github.com/danswett/agent-bridge/commit/30cfbfd64c9fdd0673c7ba78ba43a04fffc6237c),
not a cleared invitation build. Final invitation instructions await setup and release clearance.
If the controls below are missing, report your installed app version and the first blocked step.
No fleet checkout or Home Assistant setup is part of this tester path.

## What Slipgates is

Slipgates lets you follow your AI coding sessions across your PCs and phone.
When a session needs an answer, you can read the question and respond from your
phone instead of returning to that PC.

Remote approvals can authorize actions on your PC. Read each request before
answering, and use only accounts, devices and sessions you are allowed to control.
Keep a recoverable copy of important work while trying the beta.

## Install on Windows

1. Open the [download page](https://slipgates.com/download/).
2. Choose the installer for your PC:

   | Your PC | Installer |
   |---|---|
   | Intel or AMD, x64 | `Slipgates-win-Setup.exe` |
   | Windows on Arm | `Slipgates-win-arm64-Setup.exe` |

   To check, open Windows **Settings > System > About > System type**.
   Older releases may have filenames beginning `AgentBridgeApp`; use the file
   linked for that release and your architecture.
3. For an approved test, run the agreed installer. Signing is implemented but
   documented as off on this main snapshot; unsigned releases are legacy, not
   invitation-ready. Signing and clean-install acceptance must be resolved before
   invitations. Windows may show **Windows protected your PC**, even for a newly
   signed publisher. If Windows or your organization blocks it, or you cannot verify
   the download, stop and ask for help; do not change security settings.
4. Open Slipgates and go to **Settings > Get started / Agents on this machine**.

## Set up your agents at the PC

These are your actions, not instructions for an agent session to run.

1. Choose **Check agents again**. Use an installed supported CLI, or choose
   **Install CLI** for missing Copilot CLI, Claude Code or Codex and review the
   confirmation. This uses `winget` community packages and can require administrator
   approval for runtime dependencies. Existing CLIs are not upgraded and a missing
   package manager is not installed automatically. Follow the row's guidance for
   missing App Installer or a custom executable/home. Agency is organization-managed.
2. Choose **Sign in / Switch account** where offered, then **Open sign-in**.
   Slipgates opens the CLI's own terminal/browser flow; finish or cancel it yourself.
   Opening or closing that window proves neither sign-in nor provider entitlement.
   Agency sign-in is organization-managed. Your Slipgates GitHub identity is separate.
3. Choose **Set up** or **Repair** for hooks where offered and confirm the changes.
   Restart the host when requested and start **new** agent sessions; old sessions
   retain their previous hooks. Answer hook-trust prompts yourself, including Codex's.
   Foreign/unreadable hooks, custom homes or read-only legacy setup can block this
   step; preserve unrelated configuration and do not bypass refusals.
4. Approve a bridge launch folder. There is not yet an in-app folder picker in this
   snapshot. In a terminal you opened yourself, replace the example with your project:

   ```powershell
   & "$env:LOCALAPPDATA\AgentBridgeApp\current\agent-bridge-host.exe" workspace add 'C:\path\to\project' --label Project
   ```

   Restart the host from Settings as requested. This is separate from CLI folder
   trust, hook trust and permission mode; an agent cannot make those decisions for
   you. Remote folder-trust answering is off by default and needs separate
   person/device opt-in.

## Check that the selected agent works

1. In Settings' verification section, choose **Load launch choices**, then select
   **Agent to test**, an **Approved workspace**, and an Agency profile if applicable.
2. Choose **Run new test session...** and read the confirmation before **Open test session**.
   This is a real provider request and may consume paid usage. Its harmless prompt asks
   for a unique reply without tools, file access or delegation. Complete any sign-in,
   hook-trust or folder-trust prompts yourself in the test window.
3. Choose **Recheck test status**. Check the report for the new launch/session/process,
   the main agent's unique reply and a fresh hook from that same session and process.
   A successful install, sign-in window or generic **Ready** row alone is not this test.
4. A pass covers only the chosen agent and workspace, not other agents or the phone/relay.
   Repeat deliberately for each agent you intend to use. Evidence is current-host-run
   only, expires after ten minutes, and becomes stale when the verified process is no
   longer current or discovery/host availability changes. Blocked, failed, cancelled
   and stale checks are not success.

**Stop observing** does not stop or undo the launch; check its window and close it
yourself if no longer needed. If a reply is lost, recheck status before starting another
test. The current **Get started** checklist can settle after evidence from any connected
agent; it is not an all-selected-features Finish gate or a complete resumable wizard.

When an update is available, the app offers **Restart to update**. Choose a time
that works for you, read the interruption warning, then check the version and that
the host is back online.

## Connect your phone

1. On the PC, open Slipgates **Settings > Your devices** and choose
   **Sign in with GitHub**. Follow the displayed GitHub link and code.
2. On your phone, open the [Slipgates web app](https://app.slipgates.com/).
   Choose **Sign in with GitHub** and complete its displayed sign-in steps using
   the same GitHub account as the PC.
3. Return to the phone app. Start or open a coding session on your PC and check
   that it appears on the phone.
4. Try answering a harmless question. Check the original session at the PC to
   confirm it received your answer.
5. If you choose notifications, install the phone web app and allow its device/browser
   permissions. Check a harmless notification and approval away from home. If you defer
   phone setup, label the result **local-only**, not remote-ready; the local agent test
   does not verify this path.

Keep sign-in codes private. If the PC or session does not appear, check that both
devices are online and signed in to the same account. Report the first step that
did not work rather than repeatedly sending an answer.

If you installed the phone app from the old GitHub Pages address, use the new
address and sign in again. See the [address move notes](app-domain.md) for what
does and does not carry over.

## Known issues

- Signing is documented as off; unsigned builds are not invitation-ready.
  Signing alone does not establish SmartScreen reputation.
- Use the Arm installer on Windows on Arm; the x64 installer there is not a
  tested configuration.
- This tester path covers Windows and the phone web app, not native Apple apps.
- Other problems remain in the beta. The [public issue list](https://github.com/danswett/agent-bridge/issues)
  records known work; it is not a place to upload private support material.

## Send feedback and opt-in data: placeholder

**Pending #738 and #741.** This draft intentionally does not describe what Send
feedback or optional diagnostics collect, send, retain or delete.
That section will be written after those features and their reviewed wording
settle. Do not treat this placeholder as consent or permission to submit a report.
Do not send real reports through held in-app or staging feedback paths.

For existing beta conditions and data-handling notices, read the
[beta guide](beta-guide.md) and [privacy notice](https://slipgates.com/privacy).
This first draft does not replace them.

## Get help

Reply to your invitation email or write to **support@slipgates.com**.
Say which step failed, your app version and whether your PC is x64 or Arm.
Review anything you share: remove sign-in codes, tokens, prompts, source code,
project paths and other private information from text and screenshots.
Do not post personal information or support logs in public GitHub issues.

## Uninstall cleanly

1. In Windows **Settings > Apps > Installed apps**, find **Slipgates** and choose
   **Uninstall**. Older installs may use the former name, Agent Bridge.
2. Uninstall removes Slipgates' installed app, scheduled task and CLI hooks.
   It does not remove your coding CLIs or projects, or sign you out of them.
3. Your local profile remains in `%LOCALAPPDATA%\AgentBridge`, so reinstalling
   can pick up your device identity, settings and logs. If you want to remove
   that profile too, close Slipgates, uninstall first, then delete only that
   specific folder. This removes the saved local identity and settings.

Uninstalling is not a request to erase server or support records. Use the privacy
contact in the privacy notice for those requests.
