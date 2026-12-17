# Console input retirement inventory

Companion to [inbox-contract.md](inbox-contract.md) for [#6432](https://github.com/danswett/agent-bridge/issues/6432).
The owner asked (2026-12-09 01:47 PT) to remove every agent console-input path.
Sites/line counts below are a historical inventory at `main` 67b6b92b, not current-main line claims.
The public surface is `IConsoleInjector` in [Contracts.cs](../../src/AgentBridge.Host.Delivery/Contracts.cs).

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
| `AgentBridge.Host.Delivery/Copilot/CopilotPermissionAnswer.cs:45,223,284-290` | Arrow and Enter on permission prompts | App question via the SDK permission callback (slice g) | r-q |
| `AgentBridge.Host.Delivery/Claude/ClaudePlanner.cs:101-124` | Claude composer keys | Claude adapter | r-k |
| `AgentBridge.Host.Delivery/Codex/CodexApproval.cs:22-23` | Codex approval keys | Codex server approval response (slice g) | r-q |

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

1. **Stage:** r-0 installs the shared `sessions.inputOwner` gate (missing pre-upgrade row means legacy); then install each provider/path's API routes inertly behind it. Legacy launches and sessions keep their sole qualified legacy route; a landed cut alone retires nothing.
2. **Activate (r-t):** atomically bind headless launch and all required answer/resolution, reply, lane and stop/recovery routes (`Cancel`, keeper shutdown/liveness) to `inputOwner=inbox` before publishing that session. Only inbox-owned sessions refuse injector input as `unsupported:console-retired`; never dual-deliver or fall back.
3. **Delete:** after all route-offs qualify **and no legacy-owned sessions remain**, remove dead code and console-only tests; preserve tests of retained behavior.

All route-offs also require qualified f-u update-independent lifetime/status and e-s sender/discovery (§7 of the contract).
For each runtime, r-t may enable headless by default only after g, its r-q answer/permission/resolution, r-c/r-k/r-x reply, r-l lane and r-s stop/recovery paths qualify together; otherwise new launches remain exclusively legacy. Existing legacy sessions keep their route until explicitly migrated or ended under contract §6; staged API routes never take their inputs. Persist/recover exclusive ownership and reconcile legacy handoffs before migration; uncertain effects are never imported/replayed.
The upgrade fixture starts with an existing legacy session lacking an ownership row and launches another between each staged cut: replies, answers, lane mail and stop/recovery still have one usable route. Crash/recover the activation boundary; a new headless session must support all of those paths only through API, while the old session remains legacy. Assert no gap, no dual delivery and no deletion before the last legacy owner ends/migrates.
Target <=400 WHOLE, hard <=460 per implementation cut; subdivide estimated larger cuts, never assume a deletion exemption.

| Slice | Depends on | Scope | Estimated WHOLE lines |
|---|---|---|---:|
| r-0 ownership/ingress seam | e | Owns shared `sessions.inputOwner` persistence/gate and `ReplyService.cs` seam: missing row is legacy; stage inbox path inertly | 150–300 |
| r-c Copilot replies | b, h, r-0 | Copilot reply route-off, including ReplyClear | 300–460 |
| r-k Claude replies | c, h, r-0, r-c | Claude reply route-off | 200–400 |
| r-x Codex replies | d, g, h, r-0, r-k | Codex reply route-off; no question/approval paths | 200–400 |
| r-q answers (serial provider cuts) | b, c, d, g, r-0 | Every answer/permission/approval path through `Answer(questionId)`; r-q-copilot -> r-q-claude -> r-q-codex | 300–460 each |
| r-s stop/recovery staging | b, c, d, f, h, r-0 | Stage API stop/liveness before activation; retain legacy exit keys/recovery under ownership gate | 200–400 |
| r-t launch/activation | b, c, d, f, g, r-l, r-s, qualified r-q and r-c/r-k/r-x for the enabled runtime | Persist exclusive launch/input ownership; headless default only with all API routes, legacy retention/migration, trust route-off | 300–460 |
| r-l lanes and Lite | b, c, d, e, f, h, r-0 | Doorbell and lane typed route-off | 300–460 |
| r-z1…r-zN delete | all above qualified; no legacy owners remain | Files and tests by file | at most 460 each |

**File ownership:** r-c -> r-k -> r-x serialize `ReplyService.cs` after r-0.
r-s -> r-t serialize `LaunchService.cs`; the r-q provider cuts serialize `AnswerService.cs` and exclusively own permission/approval planners, including `CodexApproval.cs`. r-l owns lane/Lite files; after r-0, answer and lane cuts can parallel the reply chain.

**Deletion estimate at the pinned snapshot:** ~3,700 whole-file production lines plus ~3,000–4,500 typed-branch lines.
Matching test names cover 29,377 lines/63 files but include retained behavior; estimated console-only tests are 10,000–15,000 lines.
At 460 WHOLE per cut, roughly 35–45 deletion slices (r-z1…r-zN), more at the 400 target. Deleted lines and test edits both count.
Large files need serial partial deletions; different files can parallel. Largest snapshot files:

- tests: `AnswerFlowTests` (4,096), `AgentLiteDeliveryTests` (2,829),
  `ReplyFlowTests` (2,302), `CopilotPlannerTests` (1,485), `AgentReplyFlowTests`
  (1,361), `AgentAnswerFlowTests` (1,357), HA `AnswerTests` (1,248),
  `ReplyClearTests` (1,168), HA `ReplyTests` (1,148), `InjectorIntegrationTests` (979);
- production: `LaunchService.cs` (2,488), `AnswerService.cs` (2,083),
  `ReplyService.cs` (1,325).

Each r-z slice deletes whole files where feasible within cap, keeps the build green, and lists deleted tests in its PR body.

## Kept after retirement

- `--debug-console` launches a visible console for a person. The bridge does not type
  into it or read it, and an inbox operation for that session gets
  `unsupported:debug-console` unless the runtime was also started headless.
- An unattached stock TUI the bridge did not launch gets external inbox custody and a
  truthful `unsupported` outcome. Its composer belongs to the person.
