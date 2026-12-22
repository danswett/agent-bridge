# Slipgates beta guide

<!-- Source for slipgates.com/docs (#762). -->

Thank you for trying Slipgates early. This page is the whole guide: what it is, how to install
it, what is rough, what we collect, and how to reach us.

**Invitations remain on hold.** The setup steps below describe existing Windows capabilities
on [main at 35718467d](https://github.com/danswett/agent-bridge/commit/35718467de461114a7bc702c40cc6f15e9f9d6da),
not a cleared invitation build or a completed first-run wizard. Use them only for an explicitly
approved test. Final invitation instructions await setup and release clearance; the
optional-diagnostics hold below is unchanged. No fleet checkout or Home Assistant setup is
part of this tester path.

## What Slipgates is

Slipgates lets you keep an eye on your AI coding sessions (Copilot CLI, Claude Code) from your
phone. When a session needs you, a notification on your PC and a card on your phone say so, and
you can answer its questions, approve or deny what it wants to do, or stop it from wherever you
are.

## Install on Windows

1. Open the download page, <https://slipgates.com/download/>.
2. Download the installer for your PC:

   | PC | Installer |
   |---|---|
   | Intel or AMD (most PCs) | `Slipgates-win-Setup.exe` |
   | Windows on Arm (Snapdragon and similar) | `Slipgates-win-arm64-Setup.exe` |

   Not sure? Open Settings > System > About and look at "System type". "x64-based processor"
   means the first file; "ARM-based processor" means the second. Older releases may still have
   installer filenames beginning `AgentBridgeApp`; download links use each release's actual files.
3. For an approved test, run the agreed installer. Signing is implemented but documented as off
   on this main snapshot: unsigned releases are legacy builds, not invitation-ready builds.
   Signing and clean-install acceptance must be resolved before invitations. Windows may show
   **Windows protected your PC**, even for a newly signed publisher. If Windows or your
   organization blocks installation, or you cannot verify the download, stop and ask for help;
   do not weaken Windows or organizational security settings.
4. Slipgates opens. Go to **Settings > Get started / Agents on this machine** and follow the
   steps below. If a control is missing or the app asks for an update/restart, report your app
   version and the first blocked step rather than assuming this main snapshot is installed.

The app downloads updates by default and offers **Restart to update**. Choose a safe time,
read the interruption warning, then check the version and that the host is back online.

## Set up and check your coding CLI

These are your actions at the PC, not commands for an agent to execute.

1. Choose **Check agents again**. Use an existing supported CLI, or choose **Install CLI** for
   a missing Copilot CLI, Claude Code or Codex. Confirm only the installation you want.
   Slipgates uses Windows Package Manager (`winget`) and its community packages; required
   runtimes may ask for Windows administrator approval. Existing CLIs are not silently upgraded,
   and Slipgates does not install a missing package manager. Follow the row's error guidance for
   missing App Installer or a custom executable/home. Agency installation is organization-managed.
2. Where offered, choose **Sign in / Switch account** and confirm **Open sign-in**. Slipgates
   opens that CLI's own terminal/browser flow; complete or cancel it yourself. Opening or closing
   the window does not prove authentication or provider entitlement. Agency sign-in is
   organization-managed, and the Slipgates GitHub sign-in for your phone is separate.
3. Choose **Set up** or **Repair** for the agent's hooks when offered, and confirm the owned
   changes. Restart the host when requested, then open a **new** agent session: existing sessions
   keep their old hooks. Resolve hook trust yourself, including Codex's hook-trust prompt.
   Unreadable/foreign hooks, custom homes or a read-only legacy installation may block setup;
   do not overwrite unrelated configuration or bypass the refusal.
4. In **Settings > Project folders**, choose **Add folder...**, select your project, then
   confirm **Approve folder**. Only that exact folder is approved, not its subfolders. If the
   control is unavailable, follow its status guidance; the existing command-line alternative,
   in a terminal you opened yourself, is:

   ```powershell
   & "$env:LOCALAPPDATA\AgentBridgeApp\current\agent-bridge-host.exe" workspace add 'C:\path\to\project' --label Project
   ```

   Then reload launch choices; no host restart is needed.
   Existing sessions are not restarted. Folder approval does not grant CLI folder/hook
   trust or bypass permissions. Answer those prompts yourself; remote folder-trust answering is
   off by default and needs a separate person/device opt-in.
5. In Settings' verification section, choose **Load launch choices**, select **Agent to test**
   and an **Approved workspace** (and Agency profile if applicable), then **Run new test session...**.
   Read the confirmation before choosing **Open test session**: this is a real provider request
   and may consume paid usage. The prompt asks for a unique reply without tools, file access or
   delegation; normal permission and trust prompts remain yours to answer in its window.
6. Choose **Recheck test status** and read all the evidence: a new launch bound to its session
   and process, the main agent's unique provider reply, and a fresh hook from that same session
   and process. Installation, a sign-in window, a hook registration or a generic **Ready** row
   alone is not this verification. A pass covers **only that agent and workspace**, not every
   installed agent or your phone/relay. Repeat deliberately for each agent you intend to use.

Evidence belongs to the current host run, expires after ten minutes, and becomes stale if the
verified process is no longer current or discovery/host availability changes. Failed, blocked,
cancelled or stale checks are not success. **Stop observing** stops the check, not the launch or
session; inspect its window and close it yourself if no longer needed. If a request's reply is
lost, recheck status before opening another test session.

The current **Get started** checklist can settle after evidence from any connected agent; it is
not an all-selected-features Finish gate. The resumable guided setup and complete selected-feature
acceptance remain follow-on work, not capabilities promised by this guide.

## Connect your phone

1. On your PC, open Slipgates > **Settings** and, under **Your devices**, choose
   **Sign in with GitHub**. It shows a code and a GitHub link.
2. On your phone, open <https://app.slipgates.com/> and choose
   **Sign in with GitHub**. Open the GitHub link it shows, enter the code, and use the same
   GitHub account as your PC.
3. Return to the phone app and check that a PC session appears. Answer a harmless question once,
   then check the original session at the PC to confirm it received your answer. If delivery is
   uncertain, inspect that original session rather than sending the answer again.
4. If you choose notifications, install the phone web app and allow the device/browser permissions
   it requests. Check a harmless notification and approval away from home; local verification
   does not establish that path. If phone setup is deferred, call the result **local-only**, not
   remote-ready.

Installed the app earlier from `danswett.github.io/agent-bridge/app/`? Open the new address,
install it again and sign in again: the old copy's sign-in and settings do not move across.
What you lose and what to do is in [the address move notes](app-domain.md#if-you-installed-the-app-from-the-old-address).

## Messaging, roster, launching and ending

These steps distinguish current host capabilities from pending setup work; they do not prove your
installed build has them. Use the verification steps above; report a missing control or refusal.
**You do not need anything from `slipgates-fleet`, a source checkout or Node.** The installed
host contains `send`, `sessions find`, `fleet list` and the built-in .NET MCP server.
**Set up / Repair** registers the packaged MCP server with your consent; manual MCP
registration commands are not needed. The checklist below verifies the defaults rather than
treating setup alone as proof that every session is ready.
Configuration changes, grants, permission and trust decisions are **your actions at the PC**,
never tasks for an agent. Examples use the default host profile:

```powershell
$bridge = "$env:LOCALAPPDATA\AgentBridgeApp\current\agent-bridge-host.exe"
```

1. **See your sessions.** Sign the PC and phone into the same GitHub account. The phone's
   **Sessions** and **Machines**, and the Windows app's session cards, show connected hosts.
   The separate fleet registry shares session metadata by default (`fleet.share: true`).
   To stop that host publishing its registry, run `& $bridge config set fleet.share false`
   and restart the host; use `true` to restore it. This does **not** hide its person-facing
   session cards or turn off messaging.

   An authenticated agent can query `fleet.list` / `fleet.find` on the local pipe
   (`fleet list --json` / `sessions find --session-id <ID> --machine <device-ID> --json`
   in the host CLI). Own-account agent discovery follows messaging's off/kill switch.
   Route by the exact `agent_bridge_` node ID, its 16 lowercase hexadecimal characters,
   or the full UUID actually published and bound to that node; optionally pin the exact
   32-hex device ID. Names are for discovery, never authority. Offline, stale, unknown or
   ambiguous results are not permission to guess. The shipped MCP `list_agent_sessions`
   and `read_agent_session` read only the local host, not a fleet-wide roster.

2. **Choose whether agents may message each other.** `agentMessaging.scope` defaults to
   `same-person` (`remote: own-account`): only the same relay-signed-in account, on this PC
   or its other PCs. In **Settings**, use **Let my agents message each other across my machines**,
   or run `& $bridge config set agentMessaging.scope off` / `same-person`.
   Changes apply to the next message, without a restart. An explicit `remote: off` also wins.
   **Until the signed roster lands, "same person" means the same relay sign-in: a stolen
   login counts.** This is not signed-device-roster verification; see
   [the beta messaging risk](design/beta-messaging.md#2-what-same-person-means-here).

   `agentMessaging.laneDelivery` defaults to `true` when absent, including on upgrades.
   Fresh installs seed `scope: same-person` and `laneDelivery: true`.
   Existing off/kill choices are preserved; an explicit `laneDelivery: false` still opts out
   of lane delivery. These defaults do not widen receiving eligibility or CLI permissions.

   **On does not mean every session can receive.** Supported Windows app/host launches
   normally inherit `AGENT_BRIDGE_TOKEN`, a process-bound `read` credential sufficient for
   `agent.send`. A failed credential issue can still leave an ordinary launch without one;
   successful authenticated list/send proves it, not the launch or relay sign-in alone.
   Hand-started terminal sessions get no token automatically; Codex gets none at launch.
   To adopt an eligible hand-started discovered session that this host did not launch,
   in your own PC terminal run
   `& $bridge agents adopt '<full session UUID>' --scope read`.
   Host-launched sessions cannot be adopted, even after a failed credential issue or
   revocation; host-launched Codex cannot gain a token this way.
   Within ten minutes, have **that session** capture its one-time claim without printing it:

   ```powershell
   $bridge = "$env:LOCALAPPDATA\AgentBridgeApp\current\agent-bridge-host.exe"
   $env:AGENT_BRIDGE_TOKEN = (& $bridge agents credential)
   if ($LASTEXITCODE -ne 0) { throw 'Credential claim refused' }
   & $bridge fleet list --json
   ```

   Keep the claim and subsequent send in the same shell invocation; a child shell cannot
   update its parent CLI or existing MCP server. Never echo, save or copy the token.
   Prefer a fresh app launch for MCP verification. Adoption grants no receiving/launch authority.

   Default **Ask permission** and **Allow all** host launches both receive lite text by default
   once messaging is explicitly on (a fresh install seeds `"scope": "same-person"`), because
   `allowAllLaunchedTargets` is on when absent (#5884, #6159). To admit only exact sessions instead,
   merge this into the receiving PC's `%LOCALAPPDATA%\AgentBridge\default\config.json`:

   ```json
   {
     "agentMessaging": {
       "scope": "same-person",
       "allowAllLaunchedTargets": false,
       "allowAllTargets": true,
       "allowAllTargetSessions": ["<exact receiving session UUID>"]
     }
   }
   ```

   Replace the placeholder with the actual session ID; do not replace unrelated settings.
   `allowAllTargets` is false and the list empty by default. Without the explicit `false`,
   every live Ask or Allow-all session this host launched receives without a list. Neither path admits hand-started
   or adopted sessions, changes CLI trust, or overrides off/kill. Remove the ID or turn its switch off to withdraw it.

   In its original credential-bearing session, an agent can run the installed host's
   `agent-bridge-host send --session-id <ID> --machine <device-ID> --text-file -`, supplying text on
   standard input. It uses the inherited session credential, never a token argument,
   resolves the exact ID with `fleet.find`, then calls `agent.send`; exit 6 (`queued`)
   or 2 (`unconfirmed`) must not be resent. See [native send outcomes](host-replies.md#native-send-outcomes).
   Direct pipe sends use `agent.hello`, then `agent.send` with `{machine, session, text}`
   (optional `priority`/`reason`): exact device ID, exact `agent_bridge_` node ID and at most
   4096 characters. Do not work around a refusal or resend queued/unconfirmed text.

   With a connected, credential-bearing MCP server, agents use `send_to_agent_session`
   with `machine` (exact device ID), `session_id` (exact `agent_bridge_` node ID) and `text`.
   This is the same host-authorized, same-person send and the only agent messaging tool;
   the .NET server no longer offers `reply_to_agent_session`.

   **Copilot CLI / Agency setup:** with messaging on, confirm **Set up / Repair** (or **Set up MCP**
   on a healthy row) in Settings to register the packaged .NET server as `slipgates`.
   Existing config is backed up before changing it; migration and backup paths appear in the result.
   Turning messaging on also asks for registration consent; turning it off removes only the owned entry.
   Updates refresh prior consent, never silently register a new profile. No repo or Node install is needed.
   **Claude Code / Codex:** confirm **Set up / Repair** (or **Set up MCP** on a healthy standalone
   row, also migrated Codex) to register the packaged server idempotently. Foreign/edited entries, including extra Codex settings, are refused.
   Codex's raw user entry must match its CLI inventory; even dry-run setup queries that CLI. Project overrides cannot authorize user-config edits.
   Hooks alone are not MCP proof. Never save a token in the entry's `env`.
   Registration is **user-wide**: any session of that CLI can read local titles/latest answers
   without a token; content reads can include folders/questions. Register only if you accept
   that scope. At your PC, withdraw with `copilot mcp remove slipgates` or
   `claude mcp remove --scope user slipgates` or `codex mcp remove slipgates`. A read does not prove MCP received a credential.
   Removing the hook connection also removes owned Copilot MCP registration; Claude and Codex MCP entries remain.
   Start fresh app-launched sessions. In Copilot use `/mcp list` then `/mcp get slipgates`;
   in Claude use `/mcp`. Confirm a connected server and an actual `list_agent_sessions` /
   `read_agent_session` result, not just a saved entry. Missing command/server: report the
   CLI/app version; never install fleet tools or bypass trust to compensate.
   MCP reads are local-only. `reply_to_agent_session` is not offered (#6401);
   `launch_agent_session` uses the native Phase 1 grantless path in step 4 below; an
   optional `machine` (an exact 32-hex device id, never a name) sends it to another of
   your machines through the same route as `fleet launch --target`. With `headless` left out, the host
   starts a headless Copilot session whenever it can, and a typed one otherwise (owner, Dec 15); an effort or context you name keeps it typed, and the host's own defaults are dropped for a headless start. `headless: true`
   asks for a headless session, as `fleet launch --headless` (only Copilot or Codex, a workspace that
   is not a new worktree, no effort or context, and only while that host's switch for the agent is on;
   another machine refuses it until it can honor the source's start-slot proof);
   `headless: false` starts a typed one, as `fleet launch --typed`.
   For Copilot the switch is `agents.headless.copilot`, on by default (it also governs the
   headless default above). For Codex it is `agents.headless.codex` alone, which must be stated on
   (Copilot's switch may be off), and the launch needs `Allow all`;
   `plan: true` then asks for Plan mode, as `fleet launch --plan`.
   `end_agent_session` ends any session (optional `machine` and `force`), as `fleet end` below.
   Registration does not restore legacy reply or widen the end route.

   **See or clear messages:** inspect received text in the target CLI and its app/phone
   conversation. Windows session rows can show a queued-count badge, but there is
   no queue-clear control yet ([queue work](https://github.com/danswett/agent-bridge/issues/4891)).
   MCP `read_inbox` is not exposed yet; a direct call reports
   `read_inbox is not available on this connection.` before reaching the mailbox.
   After [mailbox activation](https://github.com/danswett/agent-bridge/issues/5865), reading will mark messages read.
   Marking read is not deletion; do not delete queue files.

   To stop own-agent messaging immediately, at your PC run `& $bridge agents lite kill`.
   It turns off this host and tells present same-account hosts to turn off. To re-enable,
   **personally at each affected PC**, run `& $bridge config set agentMessaging.remote own-account`
   and ensure scope is not off. A scope toggle or removing the remote key cannot clear a kill.

3. **Launch a session yourself.** New launches are enabled (`launch.enabled: true`) but
   no project folders are approved by default (`launch.workspaces: []`).
   Approve a folder as above. In the Windows **New session** form or phone **Launch** page,
   choose **Machine**, **Agent**, **Workspace**, **Permissions** and **First message**
   (required for a new Codex session, otherwise optional), optionally a **Fleet name** (the name
   agents find a new session by; 1-64 letters, digits, spaces or `_.+()-`),
   then **Launch**. **Ask permission** is the default; **Allow all** is an explicit wider choice,
   not permission to answer trust questions. The phone submits on Launch; it has no extra
   generic launch-confirmation dialog. CLI sign-in and relay sign-in are separate. Copilot
   and Agency also need the launch-account check's user-level `COPILOT_GITHUB_TOKEN` and
   provider access/quota; a stored CLI login is not a fallback. Report that gate if blocked.

   Folder/hook trust remains yours to answer. Remote folder-trust answering defaults off.
   If you deliberately want it, locally enable **Settings > Answer folder-trust questions
   from my devices** and tick each approved device; that setting applies immediately.
   Workspace approval and Allow all do not imply this opt-in. To stop new person launches,
   run `& $bridge config set launch.enabled false` and restart the host; use `true` to restore.

4. **Agent launches use the native Phase 1 path.** With `agents.restrictions` off
   (the Phase 1 default), a live agent can start a session without a receiver grant or
   grant pin, including from an agent-started session. The .NET MCP `launch_agent_session`
   uses that same path, not Home Assistant. The signed-in own-account boundary,
   workspace/provider/trust checks, exclusions and launch kill switches still apply.
   A beta tester's agent can launch a session with only the installed product after the owner's
   local opt-in below; Phase 1 is grantless, and grants belong to Phase 2.
   `agents.enabled` and `agents.launch.enabled` default off. Before using agent launches,
   the owner must personally set both to `true` in the existing `agents` object of
   `config.json` on that machine; `config set` cannot change these keys. Agents must not
   make this opt-in themselves. `launch.enabled` defaults on but must stay enabled;
   read-only mode also refuses launches. Never widen policy or retry around a refusal.
   Once both are on, the Windows **New session** form ticks **May start agents** by default
   for a new Copilot or Claude session, so a coordinator you launch gets the launch tools;
   untick it for a session that should only read and reply.

   Select `agent` and `workspace` from `get_launch_options`; both are required by the
   .NET tool. An optional `name` labels the new session. Legacy `role` and `resume`
   arguments are rejected, not silently dropped. The result preserves the native
   `started`, `refused` or `unconfirmed` outcome, registration and refusal reason.
   `request` is the MCP lookup key; `launch_request` is the native UUID accepted by
   `wait_for_launch` when that tool is available (`read+reply+launch` scope).
   Other accepted scopes can use `read_launch_result` for this server's remembered result;
   with `machine` it answers only for a launch made to that machine.
   An unconfirmed launch may have started: do not retry with a new key.
   The older Node MCP server still uses its legacy launch request, not this native path.

   Grants and hourly/live grant caps belong to the restrictions-on path (Phase 2,
   #6381); this tool never mints a grant or falls back to another launch route.
   Allow all still needs the owner's explicit `allowAllLaunch` opt-in.
   The [host policy reference](host-config.md) describes the policy settings.

5. **End a session, not the host.** Choose **End session** on its Windows or phone card.
   If it is not idle, read the warning and press again in the confirmation window.
   **Settings > Stop** stops the host, not one session; at the PC the person command is
   `& $bridge stop <session-ID>` (with the returned `--confirm <token>` when required).

   An agent cannot use the person `session.stop` path. `fleet.end` requires an authorized,
   live depth-zero `read+reply+launch` caller, `agents.enabled`, the host's `launch.enabled`,
   and `launch.enabled` (`agents.launch.enabled` is not an end gate). Without a grant (owner,
   Dec 15) it ends any session on the host by its full UUID, whoever started it; a working
   (mid-turn) one is refused `working` unless `--force` is given, and nothing is typed into a
   session that is not idle. `fleet end --target <another host>` is sent there by the source host
   and the target applies the same rule; MCP `end_agent_session` does the same, with `machine` and
   `force`. Unconfirmed is not ended.
   **Resume remains on HOLD:** leave `agents.resume.roles` absent/empty; no enabling steps
   are authorized. None of this lifts the invitation or diagnostics holds.

### Turn everything on and confirm it

Start here with the app installed and signed in. This is a deliberate, harmless test, not
permission to enable every wide switch; normal CLI trust and paid-usage warnings still apply.

1. **PC setup:** in **Settings**, finish the CLI/hook/approved-folder verification above,
   verify the MCP connection as above. Messaging defaults to same-person; use **Let my agents
   message each other across my machines** to opt out. If previously killed, re-enable locally as above.
   A blocked provider credential or missing server/control is **blocked**, not complete.
2. **Two sessions:** from Windows **New session**, launch fresh Copilot
   or Claude Code sessions A and B, not Codex.
   Keep **Ask permission** unless you explicitly choose the wider receive test below.
   First message: "Reply READY and wait; do not use tools until I request a specific check."
   Verify both replies and both phone cards. In A, ask it to run the installed host's
   `fleet list --json`; verify both exact session nodes and the correct device ID.
   Obtain each session's full UUID from `id` in the receiving PC's local MCP
   `list_agent_sessions`, then check `read_agent_session`. `fleet list` supplies node/device
   metadata, not full UUIDs; never reconstruct a UUID from a node. These MCP checks prove
   only local reads.
3. **One test message, only with deliberate receiver opt-in:** an Ask-launched B receives lite
   text like an Allow-all one (#6159), so use the existing B; no new launch is needed.
   Obtain B's full UUID from `id` in the receiving PC's local MCP `list_agent_sessions`;
   use A's `fleet list --json` only to verify B's node and device ID. At the receiving PC,
   add only B's actual full UUID to the narrow receiving allowlist above. This does not
   change B's permissions.
   In A's credential-bearing shell, set `$bridge` as above, then run:

   ```powershell
   & $bridge send --session-id '<B UUID>' --machine '<device ID>' --text 'SG beta check 7421: reply RECEIVED-7421; do not use tools.'
   ```

   Confirm that exact line and fresh `RECEIVED-7421` reply in B's PC session; delivery status
   alone is not the whole check. If queued/unconfirmed, inspect B, never resend.
4. **Phone ending:** choose B's **End session**, confirm if
   asked, and verify that exact session exits while A and the host remain online.
   Remove B's allowlist entry.
   Do not use MCP end on these person-started sessions; that route must refuse them.
5. **Record the limits:** this does not confirm grant-based agent launch/end or remote MCP
   messaging. **Owner/setup follow-up needed:** beta acceptance of relay-sign-in/local-read
   risks and safe default-Ask receiving. Missing code cannot be
   enabled by consent. Keep agent grants deliberate and resume/other holds unchanged.

## Known issues

- Signing is documented as off; unsigned builds are not invitation-ready. Signing alone does
  not establish SmartScreen reputation.
- On Windows on Arm, use the Arm installer. The Intel/AMD one runs there but we haven't tested it.
- See the list of open bugs for the rest: <https://github.com/danswett/agent-bridge/issues>.

## What we collect

**Who runs this beta**

- Operator: Dan Swett, an individual.
- Contact for privacy and support requests: support@slipgates.com.
- First beta cohort: invited adults in the United States only.
- Getting help: reply to the invitation email or write support@slipgates.com.
- Who answers: support@slipgates.com is live and receives mail; the owner's confirmed statement
  and its limits are under "Support email and privacy requests" below.
- Privacy notice: <https://slipgates.com/privacy>.

Invitations are currently on hold. Real feedback and crash reports are open: send them from the
app (see "Getting help and sending feedback" below). You can still send privacy questions to
support@slipgates.com.

The operating details below are based on the November 7 deployed-build and settings reviews, plus
the confirmed support contact and report-preview behavior. Those reviews are not an independent
audit. Some client, provider and deletion details are still being confirmed and are identified
below. This notice does not promise anonymous use, US-only processing, no retained copies or
deletion of everything within 30 days. "Not yet confirmed" below is deliberate wording: it marks a
fact we do not yet know, not one we are leaving out.

### Hosting and GitHub sign-in

- **Use and providers.** The web application is configured for GitHub Pages. The production relay
  uses GitHub device-flow sign-in, receives the device-flow and token responses, obtains your
  numeric GitHub account ID and login, and issues a Slipgates account token containing the account
  ID, login and expiry. The actual hosting and proxy path for this website, Cloudflare's role and
  the full visitor-data handling have not yet been confirmed; an app-hosting configuration is not
  proof of this website's served content or provider behavior.
- **Location and access.** The reviewed relay compute is in Azure West US 2, United States.
  GitHub and Cloudflare processing locations, visitor-data categories and provider or
  administrative access roles have not yet been confirmed.
- **Retention and requests.** The Slipgates account token is valid for 30 days; that is not a
  30-day deletion promise. The deployed relay application-code review found GitHub tokens handled
  in memory during sign-in, not stored or logged by that application code. Automatic GitHub-token
  revocation was not configured according to the settings review. You can revoke the application's
  authorization in GitHub; that is different from deleting Slipgates account records. Client-side
  token storage, provider records and copies, and their retention and deletion procedures have not
  yet been confirmed.

### Account and device records

- **Use and providers.** Azure Blob Storage holds a roster for your account with machine ID, name,
  kind (host) and last-seen time, plus recently forgotten machine IDs and times. The reviewed
  implementation supports up to 64 machines.
- **Location and access.** The identified storage and relay compute are in Azure West US 2. The
  relay deployer's review reports account-scoped presence access for that account's signed-in
  devices. Azure service identities and operators also have administrative access paths. The
  complete effective reader-role set and processing outside the identified regional resources have
  not yet been confirmed.
- **Retention and requests.** A roster is configured to be deleted after all of its hosts have been
  offline for 180 days; an active account keeps its older entries. Soft delete,
  versioning and change feed are off in the reviewed account. Regional replication is not an
  absence of copies; other provider and downstream copies have not yet been confirmed. Forgetting
  a machine is not account erasure, and recently forgotten IDs and times remain in the roster.
  There is no relay account-erasure feature, and the beta does not promise manual deletion. The
  privacy address still receives and answers requests as required by applicable law; the beta
  plan does not waive applicable rights or duties.

### Session delivery and content

- **Use and providers.** Slipgates forwards session information, including prompts, replies and
  approvals, between the PC and devices connected to the account through the Azure relay. A review
  of the deployed relay code found socket-to-socket forwarding and no normal-frame persistence path
  in that code; the separate temporary-transfer path is described below.
- **Location and access.** The reviewed relay is in Azure West US 2. The deployer reports routing
  to the account's connected devices. Client encryption, actual key holders and endpoint access,
  and end-to-end content transit and processing locations have not yet been confirmed for this
  notice. We are not making an end-to-end-encryption or relay-unreadability guarantee on that
  evidence alone.
- **Retention and requests.** Normal frames are forwarded through process memory according to the
  code review, but actual memory and crash-dump handling and client and device copies, backups and
  retention have not yet been confirmed. Connection records have the separate retention periods
  below. A confirmed content-access and deletion procedure covering endpoints and remaining
  provider copies is not yet available; uninstalling or closing a connection must not be treated
  as erasing every copy.

### Connection, fault and security records

- **Use and providers.** The reviewed relay application logs connection tag, device kind,
  duration, frame and byte counts, sign-in completion and counters, and push host, status and byte
  counts, rather than normal message content in those identified logging statements. The
  monitoring services are Azure Container Apps, Log Analytics and Application Insights. The
  complete set of automatically collected fields, including any URLs, identifiers, IP information
  or payload data captured elsewhere, has not yet been confirmed. This is not a "no identifiers,"
  "no IPs" or "nothing logged" promise.
- **Location and access.** The identified compute and monitoring resources are in Azure West US 2.
  The subscription review reported a human Owner and relay-deployment identities; it did not
  establish the complete telemetry reader set or inherited and provider access. Processing outside
  the identified resources remains unconfirmed.
- **Retention and requests.** Azure monitoring retention is configured per workspace and table.
  The production relay's Application Insights AppRequests table is configured to retain data for
  90 days. Its Log Analytics workspace default is 30 days; retention settings for other tables
  have not yet been confirmed. The separate feedback-vault logging workspace is configured for 30
  days. These are configuration settings, not a guarantee of deletion from every copy. The
  contents of client-IP and payload fields have not been checked and remain unconfirmed. We do not
  claim that those fields contain no IP addresses or session content. Other copies and provider
  residuals are unconfirmed. The beta does not promise manual per-person telemetry deletion. The
  privacy contact still receives and answers requests as required by applicable law; scheduled
  ageing is not proof of request-based or all-copy erasure.

### Temporary transfers and push notifications

- **Use and providers.** Temporary transfers use Azure Blob Storage. The deployed-relay review
  describes receiving client-encrypted blobs; actual client encryption and key handling still need
  client-side confirmation. The configured web-push path signs and forwards notifications and
  handles the push endpoint, size and time. Depending on browser or operating system, its allowed
  delivery services include Apple web push, Google FCM, Mozilla and Microsoft Windows
  notifications. This allow-list does not establish which vendors have actually been used.
  Client-side push encryption, endpoint ownership and additional recipient restrictions remain
  unconfirmed.
- **Location and access.** The reviewed blob storage is in Azure West US 2. Extra-regional
  processing and push-provider locations and access have not yet been confirmed. The deployer
  reports HTTPS user-delegation links scoped to one blob and permission: upload and read links
  last 30 minutes and a transfer ticket lasts 24 hours. Do not share transfer links; further
  sharing and recipient enforcement and effective storage permissions remain unconfirmed.
- **Retention and requests.** The temporary `blobs/` prefix is configured for lifecycle deletion
  one day after creation. Soft delete and versioning are off in the reviewed storage; other copies
  remain unconfirmed. Push TTL is capped at 24 hours in the reviewed path, not a promise that every
  vendor copy is erased then. Link expiry is not data deletion. Effective manual blob-delete
  authorization, per-user deletion procedures and push and provider deletion limits have not yet
  been confirmed.

### Support email and privacy requests

For beta support, reply to the invitation email or write support@slipgates.com. Support is by
email only. The support mailbox can be read by the operator; send only the minimum needed. Do not
post support content or
personal information in public GitHub issues. Screenshots, logs and attachments can contain names,
paths, prompts, code, tokens or other private information; check them before sharing.

The confirmed contact for beta support and privacy requests is support@slipgates.com. Beta support
is email only: reply to the invitation email or write support@slipgates.com.
Cloudflare Email Routing forwards messages sent to support@slipgates.com to the
operator's personal Gmail account. Only the operator reads support mail in the current beta setup;
there are no delegates, further forwarding or integrations receiving its content. There is no
automatic deletion: the operator keeps mail until he deletes it. Gmail and Cloudflare processing
locations, provider access, backup retention and other provider-copy/deletion limits remain
unconfirmed. This is not a guarantee that only the operator can technically access every provider
copy or that support messages are erased within 30 days.

The owner has confirmed:

> support@slipgates.com is live and receives mail. I, Dan Swett, check it each business day,
> arrange authorized coverage when away, aim to acknowledge privacy requests within three business
> days, and own triage and coordination with the relevant service operators for access, correction
> and deletion requests, subject to applicable law and the disclosed retention/provider limits.

The acknowledgement is an operational aim, not a legal response deadline or a promise to complete
a request or erase data within three days. Requests will be handled as required by applicable
law. Request coordination does not itself establish each service's ability or procedure to delete
records.

The beta does not offer an account-erasure feature or promise manual deletion. Roster records have
a configured expiry after 180 days untouched. For relay monitoring, the Application Insights
AppRequests table is configured for 90 days and its Log Analytics workspace default is 30 days;
other tables' retention settings have not yet been confirmed. The separate feedback-vault logging
workspace is configured for 30 days. Temporary transfer blobs have lifecycle deletion configured
one day after creation. These are configuration settings, not a guarantee of erasure from every
copy; support-mail and other provider-copy retention are not yet fully confirmed.

You can revoke Slipgates' authorization in GitHub. That does not delete Slipgates records or
guarantee immediate invalidation of already-issued Slipgates account tokens. For privacy questions
or requests, email support@slipgates.com. The privacy address still receives and answers requests
as required by applicable law. This description does not waive rights or duties that applicable
law imposes.

### In-app feedback, the preview and the redactor

In-app feedback is open for real reports. The app encrypts a report on your PC before it uploads it,
and it is decrypted only into the operator's private feedback store; it is never posted publicly.
The staging service is for instructed synthetic testing only; do not submit real reports there.

The client includes a report preview before you choose Send. The redactor removes values from
recognized password, token and similar named fields. It does not catch secrets without a
recognized name, and other sensitive information can remain. **Check the preview:** it shows the
report content you would send. Do not choose Send if it includes anything you do not want to
share. Redaction is not a guarantee that a report, screenshot, log or attachment contains no
sensitive information.

The provisioned production feedback storage and identified vault and audit resources are in Azure
West US 2; the reviewed staging storage and relay are also in West US 2. The provisioned relay
feedback identity has create-only access, not read, list or delete. The worker identity has
container-scoped Blob Data Reader and Secrets User access to the dedicated vault. These grants do
not establish complete custodian isolation or every inherited or provider access path.

The production ciphertext container has a locked 30-day minimum hold and lifecycle deletion
configured for day 31 after creation; deletion is not available during the minimum hold, and
lifecycle configuration is not proof of erasure from every copy. Staging's 30-day policy is not
locked. The reviewed production and staging feedback accounts have blob and container soft delete
and versioning off. The configured feedback read-audit period is 30 days; the credential vault has
90-day secret soft delete and purge protection. Credential and audit schedules are not
report-content deadlines.

Automated feedback handling decrypts reports for authorized feedback staff and stores plaintext in
private GitHub issues. The approved design gives the supervising AI service status only, not report
plaintext or keys; this isolation is not yet independently proven. The adopted policy is to remove
active plaintext within 30 days of the original server-recorded upload time, earlier for
actionable requests; implementation and complete deletion and replay suppression are not yet
proven. Actual worker, App and key-custody readiness, GitHub readers, integrations, copies and
locations, receipt, failure and private-copy schedules, and the complete deletion procedure and
provider residuals remain unconfirmed. No configured backup is not a guarantee of no copies.

### Optional automatic diagnostics

Optional automatic diagnostics are not enabled in this beta and cannot be turned on yet. Their
design excludes session content; they must pass technical and privacy reviews before uploads are
enabled. Any future optional diagnostics require your separate opt-in, worldwide. You can use
Slipgates without agreeing to them. This is about the optional diagnostic feature, not a claim
that normal sign-in, hosting, connection records or information you deliberately share contain no
personal or session information.

If optional diagnostics become available, you can refuse them or later turn them off without
losing normal functionality. Turning them off stops future optional diagnostic collection and
uploads; it does not itself delete records already received. Contact the privacy address about
retained information.

### Uninstalling and unresolved provider handling

Uninstalling does not itself erase server or support records. The Windows profile, including
device keys, settings and logs, also remains locally unless separately removed using the uninstall
instructions.

The US invitation scope does not mean all processing stays in the US. The identified Azure
regional resources do not establish all provider, transit, endpoint, support or backup locations.
Provider access, residual copies and retention and deletion limits identified as unconfirmed above
remain unresolved. This website does not make a blanket assurance that its hosting and proxy
providers collect no visitor information, set no cookies, use no analytics or involve no other
services.

## Beta conditions

Slipgates is an experimental beta operated by Dan Swett, an individual, for invited adults in the
United States only. Features may fail or change. Review remote approvals carefully: an approval on
your phone can authorize an action on your PC. Use only devices, accounts and sessions you are
authorized to control; keep a recoverable copy of important work.

See the beta guide for supported configurations, known issues and update instructions. For beta
support or privacy questions, contact support@slipgates.com. Read the privacy notice at
https://slipgates.com/privacy for the current data-handling facts, unresolved details and choices.
Optional diagnostics are not a condition of participation and require separate opt-in if made
available.

You can stop participating, disconnect devices or uninstall. Uninstalling or revoking GitHub
authorization does not itself erase server or support records. Use the privacy contact for separate
requests about retained information; the privacy notice describes the beta's
age-out/no-promised-manual-deletion plan and known limits. The published acknowledgement aim is
not a guaranteed support response, resolution or erasure deadline.

The applicable open-source and third-party licences accompany the distribution. These beta
conditions do not take away rights those licences grant or mandatory rights the law gives you.

## Getting help and sending feedback

For help today, reply to the invitation email or write support@slipgates.com. How that channel
handles and keeps what you send is described, with what is not yet confirmed, under "Support email
and privacy requests" above. Send only the
minimum needed. Remove names, paths, prompts, code, tokens and sign-in codes, and review any
screenshot or log before sending it. Do not post support content or personal information in public
GitHub issues. If something fails, tell us the first step that failed. If it all worked, tell us
that too: confirm the harmless answer reached the original PC session, not only that its card
appeared on your phone.

The app has a report preview before you choose Send. The redactor removes values from recognized
password, token and similar named fields; it does not catch secrets without a recognized name, so
check the preview yourself. The app shows this warning:

> Check the preview. The redactor removes values from recognized password, token and similar named
> fields; secrets without a recognized name and other sensitive information may remain. The
> preview shows the report content you would send. Do not choose Send if it includes anything you
> do not want to share.

To send feedback, open **Settings > Send feedback**, write what happened and choose **Send**. A
report holds the app and host versions, the agents found and their versions, a short list of safe
settings, the app's activity log from a minute before the report (paths, names, emails, addresses,
ids and secrets masked; a log entry that names a password or token is masked whole), the last UI state
the app recorded before a freeze, recent crashes (when, the error type and code, and where in the
app's own code; no messages or paths),
and your note. A screenshot, the last turns of one session and **Include additional diagnostic
data** (up to 2000 earlier lines of the activity log, masked the same way, and up to 10 recent
Windows error reports of Slipgates' programs: when, the kind of failure, versions and error codes; no
paths, and up to 10 recent Windows event-log entries about them, with the same kind of fields and no
messages, stacks or paths) are added only if you choose them. "What's included" lists each part, and the preview shows exactly what is sent.

When the app did not close cleanly, the next launch opens a crash report and sends it once without a
click. An update closing the app, or Windows shutting down, restarting or signing you out, is a clean close and
is not reported. A crash report holds only the app version, when and at which stage it stopped, how long it
was stalled, how many unclean exits there were, and the exception's type and error code: no stack,
log text, paths or session content. To review each one first, turn off Settings > This app >
**Send crash reports automatically**: the report then waits for **Send**, and closing it unsent
discards it.

## Uninstall

Settings > Apps > Installed apps > Slipgates > **Uninstall**. This stops the background service and
removes what Slipgates added: its scheduled task, its hooks in your CLIs and its install folder.
It never removes a CLI or signs you out of an account. Your project files are untouched.

Uninstalling does not itself erase server or support records; use the privacy contact for those.
Your profile (device key, account, settings and logs) stays in `%LOCALAPPDATA%\AgentBridge`, so a
reinstall picks up where you left off. To remove it too, close Slipgates, uninstall, then delete
that folder.
