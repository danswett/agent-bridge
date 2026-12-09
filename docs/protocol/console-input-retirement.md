# Console input retirement inventory

Companion to [inbox-contract.md](inbox-contract.md) for
[#6432](https://github.com/danswett/agent-bridge/issues/6432). The owner asked (2026-12-09
01:47 PT) to remove the console input box from every agent path. This file lists every
console read and keystroke at `main` 67b6b92b, what replaces it, and the slice that
retires it. Line numbers are at that commit. The public console surface is
`IConsoleInjector` in
[Contracts.cs:34-55](../../src/AgentBridge.Host.Delivery/Contracts.cs).

## Inventory

Paths are relative to `src/`. "Read" is a screen read and "Type" is a keystroke write.
Each "Retire in" entry names a route-off slice, which is followed by deletion.

### Injector core

| Site | Does | Replacement | Retire in |
|---|---|---|---|
| `AgentBridge.Host.Delivery/Contracts.cs:3-12` | `InjectionStatus` Typed/NothingTyped/Interrupted (the half-typed root) | Receipt states (contract §3) | r-z |
| `AgentBridge.Host.Delivery/Contracts.cs:36,41,49,53` | `InjectAsync`, `ReadScreenAsync`, `WidenAsync`, `SizeForLaunchAsync` | Adapter `Send`/`Steer`/`Cancel`/`Answer`/`Subscribe` | r-z |
| `AgentBridge.Injector/Program.cs:138,209,259,310,396,421` | `AttachConsole`, `ReadConsoleOutputCharacterW`, `WriteConsoleInputW` | none, the process is deleted | r-z |
| `AgentBridge.Host.Delivery/Windows/WorkerInjector.cs` (450 lines; `WidenAsync` L63) | Worker that runs the injector | none | r-z |
| `AgentBridge.Host.Delivery/GateTrackedInjector.cs:9-28` | Gate wrapper around inject | Kill switch in the inbox core | r-z |
| `AgentBridge.Host.Delivery/KeyPlan.cs` (195 lines; Escape L93) | Key sequences | none | r-z |

### Planners

| Site | Does | Replacement | Retire in |
|---|---|---|---|
| `AgentBridge.Host.Delivery/Copilot/CopilotPlanner.cs:53,102,206-252` | Builds Copilot keystroke plans | Copilot adapter `Send`/`Steer` | r-c |
| `AgentBridge.Host.Delivery/Copilot/CopilotReply.cs:14` | Copilot reply plan | Copilot adapter | r-c |
| `AgentBridge.Host.Delivery/Copilot/CopilotPermissionAnswer.cs:45,223,284-290` | Arrow and Enter on permission prompts | App question via the SDK permission callback | r-c |
| `AgentBridge.Host.Delivery/Claude/ClaudePlanner.cs:101-124` | Claude composer keys | Claude adapter | r-k |
| `AgentBridge.Host.Delivery/Codex/CodexApproval.cs:22-23` | Codex approval keys | Codex server approval response | r-x |

### Replies

| Site | Does | Replacement | Retire in |
|---|---|---|---|
| `AgentBridge.Host.Delivery/ReplyService.cs:229,268` | `ReplyAsync` → `DeliverAsync` | Inbox `append` or `steer` envelope | r-c, r-k, r-x |
| `AgentBridge.Host.Delivery/ReplyService.cs:445,658` | Copilot reply inject | Copilot adapter | r-c |
| `AgentBridge.Host.Delivery/ReplyService.cs:752,779` | `ClearCopilotAsync` clears the box | none; the bridge never owns the composer | r-c |
| `AgentBridge.Host.Delivery/ReplyService.cs:809,813` | `FirstReplyHoldAsync` screen read | `Subscribe` turn events (slice h) | r-c |
| `AgentBridge.Host.Delivery/ReplyService.cs:833,836` | `InputBoxAsync` box read | Receipts | r-c |
| `AgentBridge.Host.Delivery/ReplyService.cs:850,908,990` | `AgentAsync` read and inject | Adapter `Send` | r-k, r-x |
| `AgentBridge.Host.Delivery/ReplyService.cs:1059,1064` | `AwaitBoxAsync` | `Subscribe` | r-c |
| `AgentBridge.Host.Delivery/ReplyService.cs:1079,1109,1124` | `SubmitAsync` read and Enter | Adapter `Send` | r-c |
| `AgentBridge.Host.Delivery/ReplyService.Clear.cs:9,55` | `ClearComposerAsync` | none | r-c |
| `AgentBridge.Host.Delivery/ReplyService.Handoff.cs:11,14,48,189,209,251,264` | Handoff paste, submit, clear, fence, read | Inbox envelope with `expectedTurnId` | r-c |
| `AgentBridge.Host.Delivery/SubmitGuard.cs` (83 lines) | Box-state guard | Fence (contract §5) | r-c |
| `AgentBridge.Host.Delivery/Copilot/CopilotInputBox.cs` (317 lines) | Parses the composer from the screen | Receipts and runtime events | r-c |
| `AgentBridge.Host/SessionService.cs:831-849` (`replies.ReplyAsync` at L844) | Typed reply entry point | Inbox ingress | r-c |
| `AgentBridge.Host/Mcp/McpTools.cs:131-151` | MCP reply tool (gives "unknown" on timeout) | Inbox ingress plus `QueryOutcome` | r-c |
| `AgentBridge.Host/HaReplies.cs:29,44`, `AgentBridge.Host/HaRunning.cs:34` | Home Assistant replies | Inbox ingress | r-c |
| `AgentBridge.Host.Delivery/Handoff/HandoffAdapters.cs:62`, `AgentBridge.Host.Delivery/RetryEpisode.cs:78` | Reply callers | Inbox ingress | r-c |
| `AgentBridge.Protocol/ReplyClear.cs:6`, `AgentBridge.Protocol/Sessions.cs:921,969`, `AgentBridge.Host/ReplyClearWiring.cs:8`, `AgentBridge.Host/ReplyClearConfirmations.cs:11`, `AgentBridge.Host/SessionService.cs:843-844` | "Clear and send" (#804) | none; there is no box to clear | r-c |

### Answers

| Site | Does | Replacement | Retire in |
|---|---|---|---|
| `AgentBridge.Host.Delivery/AnswerService.cs:212,215,558` | `AnswerAsync` → `DeliverAsync` | `Answer(questionId)` (contract §6) | r-q |
| `AgentBridge.Host.Delivery/AnswerService.cs:1237` | Types an answer | Runtime API answer | r-q |
| `AgentBridge.Host.Delivery/AnswerService.cs:1532,1535` | `ReadRowsAsync` reads choices from the screen | Question record from the runtime event | r-q |
| `AgentBridge.Host.Delivery/AnswerService.cs:1684,1721,1742` | Copilot permission read and key | SDK permission callback | r-q |
| `AgentBridge.Host.Delivery/AnswerService.cs:1914,1989,1993` | Enter and `TypeAsync` | Runtime API answer | r-q |
| `AgentBridge.Host/SessionService.cs:585-586`, `AgentBridge.Host/HaAnswerAudit.cs:20` | Answer callers | Inbox `answer` envelope | r-q |

### Launch, stop and recovery

| Site | Does | Replacement | Retire in |
|---|---|---|---|
| `AgentBridge.Host.Delivery/Launch/LaunchService.cs:1589,1593` | `ReadLaunchScreenAsync` | Headless `Negotiate` snapshot | r-t |
| `AgentBridge.Host.Delivery/Launch/LaunchService.cs:2216,2246-2252,2276` | `AnswerTrustOnceAsync` types into the trust prompt | none. A headless launch passes trust through the API flags the owner set, and the bridge never answers a trust prompt | r-t |
| `AgentBridge.Host.Delivery/Launch/LaunchService.cs:2354,2358,2364,2366` | `ReadTrustAsync`, `StillAskingAsync` | Question events | r-t |
| `AgentBridge.Host/SessionService.cs:354` | TrustAnswers caller | none | r-t |
| `AgentBridge.Host.Delivery/Launch/LaunchedConsoleSize.cs:15` (25 lines) | Sizes the console to at least 100 columns | none in headless mode; a debug console keeps its default | r-t |
| `AgentBridge.Host.Delivery/StopService.cs:266,335-351` (inject L349) | Types exit keys | Adapter `Cancel` then keeper shutdown | r-s |
| `AgentBridge.Host.Delivery/DeafSessionWatch.cs:160-188` | Reads screen and box, then stops and resumes | Keeper liveness from events | r-s |

### Lanes, doorbell and Lite

| Site | Does | Replacement | Retire in |
|---|---|---|---|
| `AgentBridge.Host/CopilotDoorbellComposer.cs:28-30,34,40,104,112` | Rings by typing; the bell must fit one row (ENG260 F07) | Adapter wake: next-turn `Send` | r-l |
| `AgentBridge.Host/Doorbell.cs:73,103,109` | Ring and journal | Inbox outbox | r-l |
| `AgentBridge.Host/MailboxDelivery.cs:121`, `AgentBridge.Host/MailboxPersonCommands.cs:169` | `ringer.Ring` | Inbox ingress | r-l |
| `AgentBridge.Host/DeliveryLaneScheduler.Dispatch.cs:118-135,282` | Typed route and ring | Inbox routing | r-l |
| `AgentBridge.Host/DeliveryLaneScheduler.Pump.cs:88-101` | Ring needs screen Idle and Empty, Copilot only (F08) | Runtime idle event | r-l |
| `AgentBridge.Host/TargetTypingRate.cs:5` | 6 per minute typing limit | Inbox per-session budget | r-l |
| `AgentBridge.Host/Lite/LaneScreens.cs:98,102,110` (114 lines) | Lite screen reads | `Subscribe` (slice h) | r-l |
| `AgentBridge.Host/Lite/LiteDeliver.cs:57,315,449,453,464,466` | Lite delivery and composer fit | Inbox routing | r-l |
| `AgentBridge.Host/Lite/LaneComposition.cs:165`, `AgentBridge.Host/Lite/LiteReplyGate.cs:58,76,88,100` | Wire the injector into Lite | Inbox wiring | r-l |
| `AgentBridge.Host.Core/SessionSource.cs:1529` | "lane-parked: clear the input box at the machine" | Receipt `backpressure` or `unsupported` | r-l |

### Wiring and debug

| Site | Does | Replacement | Retire in |
|---|---|---|---|
| `AgentBridge.Host/Program.cs` injector registration | DI wiring | Inbox registration | r-z |
| `AgentBridge.Host/SessionWindowControl.cs:57` | Shows the window, debug only, no typing | Kept for `--debug-console` | kept |

## Retirement order

1. **Route-off, one runtime at a time.** Each route-off slice sends that runtime's
   path through the inbox adapter. The injector branch for that runtime then returns
   `unsupported:console-retired`, never keys. Each slice is at most 460 lines, and
   only one provider converges per slice (no dual delivery).
2. **Delete.** When every route-off has landed, delete the dead code and the tests that
   cover only that code.

| Slice | Depends on | Scope | Estimated WHOLE lines |
|---|---|---|---:|
| r-0 reply ingress seam | e | Owns the shared `ReplyService.cs` edit: one runtime-keyed branch to the inbox | 150–300 |
| r-c Copilot replies | b, h, r-0 | Copilot reply route-off, including ReplyClear | 300–460 |
| r-k Claude replies | c, h, r-0, r-c | Claude reply route-off | 200–400 |
| r-x Codex replies and approvals | d, g, h, r-0, r-k | Codex route-off | 200–400 |
| r-q answers | g | Every answer path through `Answer(questionId)` | 300–460 |
| r-t launch | f | Headless launch default; trust typing route-off | 300–460 |
| r-s stop and recovery | f, h, r-t | Exit keys and deaf-session recovery (shares `LaunchService.cs` with r-t) | 200–400 |
| r-l lanes and Lite | b, c, d, e, f, h | Doorbell and lane typed route-off | 300–460 |
| r-z1…r-zN delete | all of the above | Files and tests by file | at most 460 each |

**File ownership.** r-c, r-k and r-x all touch `ReplyService.cs`, so they run in that
order, one at a time, after r-0 lands the shared seam. r-t and r-s share
`LaunchService.cs` and also run in order. r-q owns `AnswerService.cs` and r-l owns the
lane and Lite files, so those two can run alongside the reply chain.

**Deletion size.** Whole-file deletions in the inventory add up to about 3,700
production lines. Removing the typed branches from `ReplyService.cs` (1,325 lines),
`AnswerService.cs` (2,083), `LaunchService.cs` (2,488), `StopService.cs` (550) and
`LiteDeliver.cs` (548) adds an estimated 3,000–4,500 more. Test files whose names match
these areas total 29,377 lines across 63 files. That overcounts, because many also test
the protocol or other behaviour. The tests that cover only console paths are an
estimated 10,000–15,000 lines.

At 460 WHOLE lines per slice this comes to roughly 35–45 deletion slices (r-z1…r-zN).
No deletion exemption from the size rule is assumed; if the pipeline later adopts one,
the count drops. Deleted lines and test edits both count toward 460.

Many files are larger than one slice, so they are cut down by a run of partial
deletions on that one file, one slice at a time. Slices on different files can run in
parallel; slices on the same file cannot. The largest are:

- tests: `AnswerFlowTests` (4,096), `AgentLiteDeliveryTests` (2,829),
  `ReplyFlowTests` (2,302), `CopilotPlannerTests` (1,485), `AgentReplyFlowTests`
  (1,361), `AgentAnswerFlowTests` (1,357), HA `AnswerTests` (1,248),
  `ReplyClearTests` (1,168), HA `ReplyTests` (1,148), `InjectorIntegrationTests` (979);
- production: `LaunchService.cs` (2,488), `AnswerService.cs` (2,083),
  `ReplyService.cs` (1,325).

Each r-z slice must:

- delete whole files where it can;
- keep the build green;
- list its deleted tests in the PR body.

## Kept after retirement

- `--debug-console` launches a visible console for a person. The bridge does not type
  into it or read it, and an inbox operation for that session gets
  `unsupported:debug-console` unless the runtime was also started headless.
- An unattached stock TUI the bridge did not launch gets external inbox custody and a
  truthful `unsupported` outcome. Its composer belongs to the person.
