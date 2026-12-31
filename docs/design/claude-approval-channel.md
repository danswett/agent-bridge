# The authenticated channel for a Claude permission-prompt decision (#1003, #3847)

Status: **design; PR A (the broker) is merged and B is the host's pipe op, of four; sensitive.** Builds on the hook-side contract in
[claude-remote-approval.md](claude-remote-approval.md) (agent-bridge #4277), which has no allow path because a decision file is unauthenticated: any
process of the same user can forge it (#3847: an unauthenticated local file never drives an answer). This note is the channel that fixes that.

## The idea: the decision never touches a file

The host holds each pending Claude prompt **in memory**. It can be resolved only by a **person's answer that arrived by the relay-authenticated
`sessions.answer` path** (the principal the host already audits as `person:<device id>`, with the escaped-command and truncated rules of #836). The
hook asks the host over the local pipe and gets the verdict in the pipe reply. There is no file for an agent to write or replay; the only input to the
decision is an authenticated device's signed answer.

## PR A (#4356): `ClaudeApprovalBroker`, host side, in memory

`Register(session, request, command)` returns an awaitable verdict (`allow`, `deny`, or none), or null when refused. `Resolve(principal, session, request, shown, verdict)`, where `shown` is the digest, trusts its caller for the principal and uses the wall clock for the deadline:
- accepts only **`person:` plus a 32-hex device id**, the relay form; `person:local` (this machine's pipe), any agent, and anything malformed is
  refused as `Principal` and the prompt keeps waiting;
- is **one-shot**: the answer is used up, so it cannot settle the next identical prompt; the same prompt registered again while the first is live is refused (null) and
  the first keeps waiting: a wait ends only by an answer, `Withdraw` or the deadline;
- gives **no verdict after the deadline** (100 s, below the hook's timeout) and a late answer is `Unknown`;
- refuses a shown message (`tool: command`, after escaping) longer than the 300-character preview as `Truncated` (the person would see a prefix of what they approve);
- is **bound to the command shown** (#958): the answer carries the digest (lower-case SHA-256 hex) of the exact text the person was shown, and an answer
  for any other command is refused as `Shown` and does not settle the prompt; a second `Register` for a session and request that is still waiting is
  **refused** (it returns nothing), never a replacement, so the prompt on screen cannot be swapped under the person. The text passed to `Register` and
  digested is the text **after the surface's escaping**, which can be longer than the raw command; the broker does no escaping, so PR B and C must pass
  exactly what the person sees, and the 300-character rule applies to that text;
- checks the deadline itself when an answer arrives, so a delayed timer callback cannot let a late answer through; a wait that is not finite and positive
  is refused when the broker is built;
- holds at most 4 prompts per session and 256 in all (each up to the wait); a further `Register` is refused (null). A command over the preview is never hashed, and text
  that is not well-formed (a lone surrogate) is refused with `ArgumentException`, never turned into U+FFFD, so two texts cannot share a digest;
- refuses a verdict other than exactly `allow` or `deny`; `Withdraw(session)` ends a session's waits with no verdict.

**Not in this PR:** no pipe op, no hook change, no registration, no tracker listing, no app or push; **nothing constructs the broker** (a test pins
that only B's op mentions it besides), and the `permissions.claudeApproval` setting does not exist yet, so the feature is off.

## What the broker does not show (stated plainly)

That `person:<id>` really is a person is the existing relay and device-grant authentication of `sessions.answer`, which this reuses and does not
re-prove. The local pipe's `person:local` is refused here on purpose: a local caller is not shown to be a person, so a person answers through the
relay or at the machine. That the asker over the pipe is that session's own hook is not shown: B checks only an agent-classified connection holding the session's credential.

## The other PRs (C and D not started)

- **B (the pipe op, this change; the hook client is C): `approval.wait`.** Request `{ "event": "<the hook's raw PermissionRequest event, JSON text, at most 16384 characters>" }`;
  reply `{ "verdict": "allow" | "deny" | "none", "reason"?: one word }`: **none means the hook shows Claude's own prompt at the machine, never an allow**. The host, not the
  hook, derives the session, tool, input and request id (16 hex digits of SHA-256 over `session\ntool\ninput`) and builds the text shown
  (after `ShownText.Reveal`: `tool: command` only for `Bash` or `PowerShell` whose other fields are at most a `description` and a `timeout`, each once; otherwise `tool: <raw input>`, so no field is hidden); the broker digests it. The caller check is `agent.hello`'s (#4287, #4302, #4303), reused, and the event's
  `session_id` must be that credential's session. `none` reasons: `bad-event`, `caller`, `busy`, `truncated` (at once), `timeout`. Off: the op is offered only if the host is
  handed it; nothing hands it and the setting does not exist. Still to close in C: the hook verifying the pipe server is the host.
- **C: the listing and the surfaces.** The tracker lists the prompt as answerable (not `atMachine`) when readable and not truncated; `host-answers.md`,
  the app and push follow; the setting `permissions.claudeApproval` (default off) appears here.
- **D: the live check** from #4277's body, then turning it on.

## C in detail (proposed; needs the owner's yes through the Chief before code)

C ships in three PRs, each off unless `permissions.claudeApproval` is true (default false, Windows only):

- **C1, host.** The setting. When on, the host builds one `ClaudeApprovalBroker` and hands `ClaudeApprovalWait` to `LocalApi` (the pins that nothing
  constructs them move to "only when the setting is on"). On `Register` the host lists the prompt as an approval `Question` whose id is new per
  registration and maps, in memory, to `(session, request, digest of the text listed)`; the listed message is that exact text, so the app needs no
  new field. `sessions.answer` for such an id calls `Resolve("person:" + the relay channel's device id, session, request, digest, allow|deny)`:
  the local pipe and an agent never reach it (`Principal`), and a text that changed gets a new id, so an old answer is `Unknown`. A message with
  escapes reuses #803 (`Escaped`, signed `Confirm` for Approve). The broker's result maps to the existing `AnswerOutcome`s; nothing types a key.
- **C2, hook.** The hook client: when the setting is on, the `PermissionRequest` hook sends `approval.wait` and prints the verdict
  (`allow` or `deny`), else nothing. Before it sends, it proves the pipe server is the host (the server process's image and owner, as
  `agent.hello` checks the client), so a same-user process squatting the pipe name cannot hand it an allow. The file-based
  `ClaudeApproval.AuthenticatedChannel` contract is retired, not enabled.
  Built, first half (#9069): `ClaudeApprovalClient` (the proof: the server's image is the one the hook pointer's `host` names, and its owner and
  elevation are this user's; then `hello`, `agent.hello` with the inherited `AGENT_BRIDGE_TOKEN`, `approval.wait`), `claude permission` in
  `HookRunner` (not spooled; no credential, pointer or proof prints nothing), and `pipe`/`host` in the pointer. Not yet registered with Claude.
  The host refuses .NET startup hooks (`StartupHookSupport` off). The launcher (`HostLauncher`, and the app's root-alias and `HostManager`
  starts) starts the host with every `CORECLR_`, `COR_` and `COMPlus_` variable removed, and `DOTNET_PROFILER*`, `DOTNET_STARTUP_HOOKS`
  and `DOTNET_ENABLE_PROFILING` too, so the environment that starts the unchanged image cannot load code into its runtime.
  Not stopped: a same-user process that can rewrite the pointer, replace the host image it names, or write into the running host's memory,
  and code already inside the host (see the threat model below: a stated non-goal).
  Built, second half (#9069): set up registers `PermissionRequest` (`claude permission`, timeout 120 s) only with the setting on, on Windows,
  and not read-only, and a set up with it off removes it (set up again after changing it). The decision-file contract and its tests are deleted.
- **C3, surfaces.** `host-answers.md`, the app's Approve/Deny on a Claude prompt, and push, from the listing in C1. No change to the protocol's shape.
  Built (#9070): no client change was needed, since the PWA draws Approve/Deny for any held approval, and the Windows app and Home Assistant for any approval drawn as written (otherwise it shows there as answered at the machine), and push follows the session's question. Documented in
  `host-answers.md`, `host-config.md` and `parity.md`.
  Fixed (#9707 item 1): the prompt was listed bare (`Bash: ls | sort`), which the Windows app's and Home Assistant's no-block rule
  (`ApprovalShape.DrawsAsWritten`) left to the machine for `|`, `*`, `\` and the like. It is now listed as `Allow **<tool>**?` over the command or
  input in a fence longer than any backtick run in it; the rule is unchanged. A fence-shaped line, or a listing past 300 characters, still goes to the machine.

Never: an allow without a person's relay-authenticated answer, a timeout or default allow, or "remember".

## Threat model and non-goals

In scope: a same-user process that does not hold the user's full power over the host. Such a process can squat the pipe name; C2's proof
refuses a squatter. The launcher starts the host with a scrubbed environment, so an inherited profiler or startup-hook variable cannot load
code into it. A host started outside the launcher with such an environment has code already inside it: a non-goal below.

Non-goal (S58 ruling on #10181): code already inside the host is not checked for. A same-user process that can write into the running
host's memory (code injection into the live process, by any means) already has the user's own power, so it is outside the approval-authority boundary. The channel does not try to detect it and
no further bar is planned. The same holds for a process that can rewrite the hook pointer or replace the host image it names.

Non-goal: a same-user profiler or debugger attach to the running host over the .NET diagnostics pipe is the same class. Turning
`DOTNET_EnableDiagnostics` off against keeping `dotnet-dump`/`trace` on hosts is tracked in #10216.
