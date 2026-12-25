# Busy intake and mailbox reader for Claude and Codex sessions (#6161)

Part of https://github.com/danswett/agent-bridge/issues/6161 (epic https://github.com/danswett/agent-bridge/issues/5863).
Pattern sources: [#2468](https://github.com/danswett/agent-bridge/issues/2468) (reply `mode`
queue|steer) and [#6154](https://github.com/danswett/agent-bridge/issues/6154) (Copilot Ctrl+Q queue
or capped Enter steer for agent messages and doorbell rings).

**Status, Dec 7, 2026, 18:45 PT:** design only. Nothing here enables a setting, qualifies a native
key, or changes runtime behavior. [Message delivery](../message-delivery.md),
[busy-session delivery](busy-session-delivery.md) and
[doorbell and mailbox delivery](doorbell-mailbox-delivery.md) (DMD) stay the implementation
references. Each slice below updates normative docs in the same PR that changes behavior.

## Why

On a lane host (`agentMessaging.laneDelivery` on, the fresh-install default), Claude and Codex
sessions get every normal or fyi agent message typed in, and only when the session is positively
idle with an empty box. Only an authorized `urgent` send skips the idle wait today: it submits
the steer key (Enter) with an empty box (`RequireIdle = false`,
`DeliveryLaneScheduler.Dispatch.cs`). A working Claude or Codex session that runs for many
minutes builds the same backlog #5863 describes for Copilot. These sessions have no designed
path off it:

- #6154 designs a Copilot queue key while working (mapped, still `Unknown` and unqualified);
  no equivalent is designed for Claude or Codex.
- The mailbox (DMD section 5, Q5 "Copilot CLI first, Claude later") routed only Copilot sessions
  until Chief S54 brought Claude Code on (see "Mailbox reader for Claude and Codex" below); Codex
  sessions stay on the typed route whatever `messageDelivery.mailbox` says.

## Current state (fresh main f5b8ba907)

| Area | Claude | Codex | Evidence |
|---|---|---|---|
| Lane send to a working session | Normal/fyi held until idle; authorized urgent submits Enter | Same | `SubmitGuard` logs `submit deferred reason=busy`; `QueueSubmitPolicy.Select` (urgent returns `Steer`); `DeliveryLaneScheduler.Dispatch.cs` `RequireIdle`; [host-config.md](../host-config.md) `laneDelivery` row |
| Native queue input | None in the box. Typing while working is a `queue-operation` `enqueue`; consumption is a later `user` row with `promptSource: "queued"` | Tab mapped, unqualified | `QueueSubmitPolicy.Inputs`: Claude `Enqueue = null`, Codex `Tab` |
| Capability table | `Unsupported` on every terminal | `Unknown` on every terminal | `QueueSubmitPolicy.Capabilities` |
| Separate queue command | None | `codex queue --thread <THREAD> --message <TEXT>` (0.167.1 help, Nov 13) | [parity.md](../parity.md) "Replies to Claude and Codex" row |
| Legacy busy path | `claudeBusyQueue`, counts only with `laneDelivery` off; inert on lane hosts | None | [message-delivery.md](../message-delivery.md#busy-sends-to-claude-let-claude-code-queue-part-of-2568-proposed-owner-decision-pending) |
| Reply `mode` (#2468) | Contract: working Claude reports `queue`, idle `steer`; host never reads `.Mode` | Contract: `steer` | parity.md; `src/AgentBridge.Protocol/ReplyMode.cs` |
| Mailbox route | Typed only | Typed only | `MailboxRoute.Covers`: `agent == AgentKind.Copilot` |
| Proven reader | `inbox-reader v1` registration and a CLI `inbox read` prove the Claude incarnation (slice 6); a proven Claude reader rings (#8149) | Same binding, but its MCP server gets no credential (none for a new launch; `env_vars = []`), so only a CLI read can prove it (slice 6) | `MailboxRoute.ProvenReaderGate`, `InboxReadOps`, `InboxReaderRegistrationTests` |

The legacy Claude design is worth reusing for its evidence, not its plumbing. It ran on the Lite
`AgentAsync` path with an in-memory status store, a depth cap of one and a 120-second watch. Its
SRE plan is [busy-claude-queue-qualification.md](busy-claude-queue-qualification.md) (cases A-H).
On lane hosts it is superseded: case F1 records that Claude stays host-held until idle.

## Queue and steer equivalents

The #6154 decision function takes (agent, terminal, idle, empty, urgent) and answers a key or
"wait". This note proposes the Claude and Codex rows of that one function. It adds no second
function or setting. A row that is not qualified answers "wait", exactly as today.

| Agent | Idle | Working, normal | Working, urgent (cap 1 per session per 60 s) |
|---|---|---|---|
| Copilot (#6154) | Enter | text, 300 ms, Ctrl+Q | Enter |
| Claude | Enter | text, Enter. Claude Code queues it (`enqueue`); no separate queue key exists | Enter (today's path, unchanged). Claude has no in-turn steer, so it lands in Claude's own queue |
| Codex, option A | Enter | text, Tab (`QueueSubmitPolicy` mapping), only once qualified | Enter (today's path, unchanged) |
| Codex, option B | Enter | No keys: `codex queue --thread <id> --message <framed text>` run by the host | Enter (today's path, unchanged) |

**Claude.** Typing into a working Claude is the queue operation; Enter does not steer. So the
queue-or-steer choice collapses to "queue while working, submit while idle". Today's urgent Enter
to a working Claude already lands in Claude's queue, unsettled; this note leaves that path alone,
and slice 1 makes it use the same acceptance and consumption rules. The normal row needs these
mechanisms:

- **Acceptance:** the transcript `enqueue` row with the exact framed text, within the 60 s confirm
  window. This gives `delivery: "queued"`, never `delivered`.
- **Consumption candidate:** the later `user` row with `promptSource: "queued"` and the same
  words. Text equality alone, even with copied request/sender markers, never settles or
  releases: busy-session-delivery Q5 requires independently verified request-bound provenance
  bound to the reservation, framing, account and incarnation, and a flushed consumed outcome
  before the latch releases. Until that Q5 proof contract is ruled and qualified for Claude, the
  row stays `Unconfirmed` with the latch held. A missing consumption retains, reports
  `consumptionUnconfirmed` and never resends.
- **Depth cap one per session**, derived from the transcript tail (an unconsumed relay-framed
  `enqueue` since the current process started), as the legacy design did. Over the cap the lane
  waits. It does not refuse `queueHeld`, because lane sends are already durably `queued`.
- **Composer:** positively empty, or exactly `ClaudeComposer.QueuedHint`. Any other content waits.
  Host launches keep `CLAUDE_CODE_ENABLE_PROMPT_SUGGESTION=false`.
- **Release:** Q5-proven consumption, a Claude process restart or the session ending. Never a timer, a host
  restart, or an unproven `remove`.
- **Attribution:** keep the arm fresh while the item is held, as the legacy design specified.

**Codex.** Two candidates. The qualification slice measures both and the owner picks one (O2).
Option A reuses the lane's typed path, so the composer, 80-column and own-prefix guards apply
unchanged, but it depends on Tab meaning "queue" in the installed TUI on every terminal. Option B
types nothing into the box, so it cannot hit a draft or a stale screen. It needs these, all
unproven today:

- the thread id, from the session's identity
- a host-run child process, which the launch scope and audit rules must cover
- proof in the transcript that the message was queued and then consumed

Until a slice qualifies one option, Codex stays idle-only.

**Reply `mode` (#2468).** The host reports the mode it actually used: `queue` for a working
Claude that accepted an `enqueue`, and for Codex only once its row is qualified; `steer` for an
idle submit. Absent mode still reads as `steer` for older clients. The host advertises
`sessions.reply.queue` only for an (agent, terminal) row it has qualified, never per agent family.

## Mailbox reader for Claude and Codex

The doorbell pattern fits both agents with no change to the doorbell format. It is one short
ASCII line typed under the usual fences, followed by `inbox read`. The gate is the reader:

1. **Producer.** The bridge MCP server's `inbox-reader v1` registration (#6156) must also run when
   the server is loaded by Claude Code or Codex. The incarnation it names must resolve through
   the same session-id plus ancestry binding (`inbox read`, #5918) to the Claude or Codex process,
   not to the MCP server's own process.
2. **CLI fallback.** DMD section 5 also counts a successful `inbox read` from the incarnation as
   proof. The reader slice must show whether today's gate records that. If not, the MCP
   registration is the only proof, and a session without it stays typed.
3. **Route.** `MailboxRoute.Covers` gains Claude, then Codex, each behind its own proof. There is
   no new setting. `messageDelivery.mailbox` keeps its values, and `fleet`/`all` start covering an
   agent only when the release containing that slice is installed. The DMD Q5 owner answer
   ("Claude later") is the gate. The Claude reader leaf is filed only once Copilot is proven in
   the fleet (#5943 rollout check, #5865 activation). **Claude done (Chief S54):** a Claude Code
   incarnation whose reader is proven (MCP `inbox-reader v1` or an `inbox read`) is mailboxed and
   rung under the composer's agents rules, its keys behind its reply fence (launch, guard, the
   running Claude process). An unproven one is probed like Copilot (#8536; its agent mail is held,
   never typed, until a read proves it). A probe left in a Claude box can only be resubmitted, never
   cleared, because the Claude composer has no own-text clear: one left with no Enter is submitted
   (unless a turn began since its paste: the line back in the box is then the person's, and the
   probe's ownership is released without a key),
   and one whose Enter went but stayed in the box is entered once more on a fresh exact idle read
   (#8543 review). A recovery that keys nothing still spends one of its two tries, so it never
   retries every pass; after two the mail waits for the next probe. Codex is still typed.
4. **Launch prompt.** The fleet launch text that asks the agent to run `inbox read` once (#5942)
   gains the Claude and Codex launch paths.
5. **Doorbell key.** On a working Claude the doorbell is typed and queued by Claude like any
   message: one queued doorbell at a time, under the same depth cap. On Codex it follows the
   chosen option. An idle session gets Enter.

A mailboxed Claude or Codex session no longer needs a busy queue for message bodies: only the
doorbell line waits or queues. That makes the reader the larger win. The busy-intake rows still
matter for sessions without a proven reader and for typed fallback.

**Slice 6 findings.** Nothing in the producer is Copilot's. The MCP server registers whenever its
`agent.hello` credential names a session with read scope (`McpHost.OpenAsync`). The host binds
that registration, or any successful `inbox read`, to the live session whose process is in the
caller's ancestry: the agent process, never the MCP server's own. `InboxReaderRegistrationTests`
pins both doors under Claude and Codex process images. It also pins the route under `all` and
`fleet`: a proven Claude reader rings (#8149); a proven Codex reader stays typed (proof data only).

- **Claude:** both doors can prove it. The host chooses Claude's session id and issues its
  credential, and the bridge MCP entry runs the host's `mcp` command. A live check that the
  credential reaches the MCP server belongs to slice 7's qualification.
- **Codex:** only a CLI read, which names the session itself, can prove it today. The agent
  chooses a new Codex session's id, so a fresh host launch has no session to bind a credential to
  (`LaunchService`; a resume names its id and gets one). Either way Codex's MCP entry passes no
  environment (`env_vars = []`), so no credential reaches the MCP server. An MCP registration
  from Codex needs a credential route to its server, and a credential design for new sessions'
  agent-chosen ids: an owner decision before slice 7's Codex part.

## Slice plan

Each runtime slice: tests first, fakes only (composer, transcript, clock, process, pipe), no live
sessions or hosts, sensitive (both-family review), at most 460 WHOLE. Live checks run on
disposable Azure VMs only, as SRE qualification (busy-claude-queue-qualification.md style).

| # | Slice | Done when | Likely files | After |
|---|---|---|---|---|
| 0 | This design note | Merged; owner questions O1-O4 answered on #6161 | this file | none |
| 1 | Claude lane row, inert | The decision function plans text and Enter for a working Claude only when a new capability row says `Verified` (default `Unsupported`, so production is unchanged). Tests: enqueue gives `queued`, a matching `promptSource: "queued"` row alone stays `Unconfirmed` with the latch held, the depth cap waits, the hint-only composer is admitted, any draft waits, restart releases | `QueueSubmitPolicy.cs`, the Claude transcript watcher in Host.Delivery, tests | #6154 decision function merged; O1 |
| 2 | Claude qualification | SRE runs cases A-H adapted to the lane on a disposable VM; the capability row flips to `Verified` for the qualified terminal(s) with evidence; the parity row is updated | `QueueSubmitPolicy.cs` (data only), parity.md, qualification doc | 1 |
| 3 | Codex probe | Installed Codex help and a disposable-VM capture recorded for Tab and `codex queue`: what each writes to the transcript and how consumption appears | parity.md, this file | O2 |
| 4 | Codex lane row, inert | As slice 1 for the option O2 picks; idle-only until slice 5 | `QueueSubmitPolicy.cs` or a new host-run queue sender, tests | 3 |
| 5 | Codex qualification | As slice 2 | data, parity.md | 4 |
| 6 | Reader producer for Claude and Codex | `inbox-reader v1` registered from Claude- and Codex-loaded bridge MCP servers, bound to the agent incarnation; a CLI read either proves or is documented not to | MCP server registration, `MailboxRoute.cs`, tests | #6156; O3 |
| 7 | Route Claude, then Codex | `Covers` admits each agent with a proven reader; fallback, migration and doorbell rules unchanged; DMD and host-config rows updated | `MailboxRoute.cs`, DMD, host-config.md | 6; Copilot proven (#5943) |
| 8 | Reply `mode` reporting | `session.reply` results report the mode used per the table above; capability advertised per qualified row | Host.Delivery reply planning, docs/host-replies.md | 2 or 5 |

Slices 1, 3 and 6 are independent of each other. Slice 7's Claude part is the "Claude reader
leaf" DMD Q5 defers. File it only when its "After" column is met.

## Safety and rollback

- No new setting. Existing kill and off switches cover every slice: `agents lite kill`, the
  `agentMessaging.scope`/`remote` off switch, `laneDelivery false` and
  `messageDelivery.mailbox off`. A capability row is data in the release, so rollback is a revert.
- Every existing guard is kept: protected prompts, drafts, the 80-column rule, own-prefix and replay
  fences. A possible handoff is never retyped, and nothing is ever sent as Esc, Ctrl+C or a forced
  submit.
- Logs carry ids, counts and closed reasons only; never text.

## Open questions for the owner

- **O1** Claude: activate busy intake (slices 1-2), or rule Claude idle-only until the reader
  (slices 6-7) lands? Recommendation: build the reader first. Fleet Claude sessions would then
  need only the doorbell to queue, and slice 1 stays as the fallback for unproven sessions.
- **O2** Codex: Tab in the box (option A), `codex queue` (option B), or idle-only?
  Recommendation: probe both (slice 3) before choosing. Option B avoids composer risk but adds a
  host-run process.
- **O3** May the bridge MCP server register `inbox-reader v1` under Claude and Codex before Copilot
  is proven, behind the Copilot-only route? It would gain proof data but deliver nothing.
- **O4** Should today's urgent Enter to a working Claude (which only lands in Claude's queue, since
  Claude has no in-turn steer) keep its urgent cap, or be treated as a normal queued send?
