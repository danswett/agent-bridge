# Session adoption: one input path (ACP inbox), no typing

Status: **accepted by Engineering** (Dec 13 2026, 14:00 PT) with the answers and conditions in section 8 (LANE-NATIVE). Owner ruling, Dec 13 13:18 PT (relayed by Chief S53):
"I don't want any typing anymore. It's too fragile and I don't want to maintain two paths. I want a durable way to adopt sessions
into slipgates."

This builds on [inbox-contract.md](../protocol/inbox-contract.md) §6 (launch mode, `inputOwner`, r-t activation) and
[console-input-retirement.md](../protocol/console-input-retirement.md) (the inventory of console input). It is not the credential
adoption of `agent-bridge-host agents adopt` (an agent credential for a running process); that is unrelated and unchanged.

## 1. Decisions

1. **One path.** After r-t, every migrated session's input goes through the inbox over ACP (Copilot `copilot --acp` under a keeper; each
   runtime as its headless adapter qualifies, Copilot first).
   Typed replies, typed doorbells, typed answers and screen reads are never a fallback for an inbox-owned session, and are
   deleted (section 5) after the owner's reliability gate (section 9).
2. **Adoption.** A session started outside Slipgates (a person's terminal, a legacy launch) can be adopted: Slipgates takes it over
   headless under a keeper through ACP `session/load` of the **same session id**, with its history, and from then on all input is
   inbox-only (`inputOwner = inbox`).
3. **Migration.** Every fleet session moves in the owner's rollout order (section 4): new readers launch headless, builders are
   ended and relaunched headless at idle, and leads and person-started sessions are adopted at idle.

## 2. What `session/load` does (live, MESSAGING, CLI 1.0.125, Dec 13)

- **History is intact.** After the creating process exits, `session/load` replays the user and agent chunks, and the model
  recalls earlier context.
- **No lock and no refusal.** A second process can load a session another process holds. Both then prompt, the on-disk log
  interleaves both, and each process's context misses the other's turns (split brain).
- **Busy.** A load during a turn sees a partial turn; asked again, the model redid the work.
- **Not yet tested:** a session held by an interactive terminal (TUI) process at the time of the load.

**Rule:** adopt only when **every** process holding the session id is **proven to have exited**, the session was **idle** when it
exited, and no holder exists at the moment of the load. Nothing in the CLI prevents a double holder, so the host must, and it
cannot stop a person resuming the same id in a terminal later; it detects that instead (step 6).

## 3. The adopt action

Owned by LANE-NATIVE (action, keeper). MESSAGING owns and qualifies the ACP `session/load` adapter path.

**Who may adopt** (Eng, Q1). A person-started session is adopted only by that person's press, from the Windows app or PWA. The
Chief may adopt only an agent-launched fleet session, never a lead, by the `fleet end` rules (exact launch record).

**Where** (Eng, Q4). On the host that holds the session's files (Copilot `session-state`), by a local press first (A2). A remote
adoption goes through the signed fleet path, as `fleet end --target` does, in A6, with the same exact-head fences and a
same-account check.

**Steps** (persisted as one record per logical session, so a host restart resumes or rolls back at the step it reached):

1. **Admit.** The session is a Copilot session discovery knows. Discovery returns one row per session id even when several
   processes hold it (`Discovery.cs`), so admission reconciles **all** holders (every `inuse.<pid>.lock` and process naming the
   id): exactly one live holder, or none. It is idle and quiet: no question, no attention, no background agent or shell, no
   lane handoff in flight (queued items not yet handed off move into the inbox at Quiesce), no open approval. It is not already inbox-owned, not mid-launch or mid-end, and discovery
   is not held for Copilot.
2. **Quiesce legacy.** Compare-and-set `inputOwner: legacy -> adopting`. The legacy lane stops dispatching to the session, and
   in-flight handoffs settle or are reconciled (inbox-contract §6). From here no route types into it.
3. **End the old process, never by typing.** Admission can go stale: a person can start a turn, or `/resume` can switch the
   process to another session without changing its pid or command line (`Discovery.cs`). So:
   - A session Slipgates' legacy console started is ended by terminating its tree, but only after identity (the process still
     holds **this** session id), quiet, and the absence of any person holder (raw lock and process evidence, Eng condition c) are
     proven again at that moment, as `EndWhenIdleService` rechecks at dispatch. After a
     host restart, the recheck is made again; nothing is terminated on an old proof.
   - A person's own terminal is **not** terminated by the host. **The press comes first, on the live card** (owner, Dec 13 21:15:
     closing the window first would remove the card): the press admits the session with its one live holder, records that holder's
     exact pid and start time, and moves `inputOwner` to `adopting` (step 2), so new mail is held. The card shows
     **Adopting: close the terminal to finish** with **Cancel**. The person then exits the runtime (closes the window or types
     `/exit`); the host matches **that exact process's** exit as the adoption hand-off, not as a session end, and keeps the card.
     **Cancel** before the exit moves `adopting -> legacy`, hands held items back to the lane, and the session goes on as before. Any
     other holder appearing meanwhile, or the recorded process switching session (`/resume`), cancels the adoption the same way.
     Eng's conditions on this flow (Dec 13 21:16): **(1)** the hand-off needs proof, not just a pid exit: that pid and start time held
     **this** session id (its `inuse` lock) at the press and again just before the exit, and no other holder exists at the load;
     **(2)** if the process exited mid-turn, a partial turn is never loaded silently: the card stays **Adopting** with a warning and the
     person confirms or cancels; **(3)** pending adoption never holds mail forever: mail queues and is delivered after the load, and a
     pending adoption with no exit within 30 minutes, or a failed load, returns to a visible state the person can retry or cancel, never typing.
     Ending a person's terminal for them would interrupt input the host cannot fence.
   Wait for **proof of exit**: the exact pid and start time are gone, and no other holder appeared. A process whose start time
   cannot be read cannot prove exit, so adoption is refused.
4. **Load.** Recheck that no process holds the id, a person's included, from raw lock and process evidence (Eng, condition c). Start the keeper through the durable launch-once record (`HeadlessLaunch`:
   persisted request id and nonce, authenticated keeper registration, reattach and the 10 s replacement rule of inbox-contract
   §7.6). The adoption record names that request id, so a host restart reattaches the registered keeper, or reconciles an
   uncertain start; it never starts a second runtime for the id. The keeper starts `copilot --acp` in the session's working directory.
   The permissions are the ones the adopter chose (`AcpPermissions`: Allow all or Ask). The keeper sends `session/load` for the
   same session id and checks that the replay is intact (MESSAGING's adapter). The new process gets a new agent credential, and
   `runtimeEpoch` is bumped.
5. **Commit.** Compare-and-set `inputOwner: adopting -> inbox` **before** the session is published as adopted. Its fleet row
   keeps its session id, name, display role and launch provenance, marked as an adoption, never a new launch.

6. **After adoption.** A second holder of the id (a person running `copilot --resume <id>` in a terminal) must be detected from the
   raw evidence: every `inuse.<pid>.lock` and process naming the id, checked continuously. Discovery's session rows collapse
   holders to one per id (`Discovery.cs`), so they cannot show it; this check is new (slice A5b). On a second holder the host pauses
   inbox delivery to the session, settles or reconciles work already in flight as inbox-contract §6 requires for a migration, and
   tells the person, rather than letting two runtimes prompt.

**Failure after step 3** (Eng, condition b). The old process is gone, so there is no way back to typing. A failed load is retried
by the keeper under the same record. If it still fails, the session shows a visible **adopting-failed** state; nothing can type
into it, and a person retries or ends it. It never falls back to legacy input.

**Refusals** (each a fixed reason, nothing changed):

- `busy`: the session is working, compacting, or has background work.
- `question-open`: a question, approval or attention is pending.
- `pending-delivery`: the lane has a handoff in flight for the session. Queued items not yet handed off do not refuse: Quiesce moves them into the inbox (section 4, "Adopting the Chief").
- `not-copilot`: Claude and Codex wait for their headless adapters (inbox-contract §6 table).
- `exit-unproven`: the old process could not be proven to have exited, or its start time is unreadable.
- `holder-present`: more than one process holds the id, or one appeared before the load.
- `person-holder`: a person's own terminal holds the session and the press did not come from that person, or the holder changed since
  the press. For the person's own press on a live card, the holder is expected: adoption waits for its exit (step 3).
- `already-owned`: the session is already inbox-owned, or another adoption or launch holds it.
- `headless-off`: `agents.headless.copilot` is off on this host; the refusal names the setting (section 4). An adoption already
  in progress still completes.
- `discovery-held`, `kill-switch`, `read-only`: as for launch and end.
- `scope`: the caller may not adopt this session (section 3, "Who may adopt").

## 4. Migration of the fleet

- **Scope: qualified runtimes only.** r-t and this migration are runtime-specific (inbox-contract §6): Copilot first. Claude and
  Codex sessions keep their current owner until their headless adapters qualify. They are not ended with a promise of a
  headless successor, and their legacy routes are deleted only after their own migration.
- **Readers:** new readers launch headless (rollout step 3); a legacy reader finishes its read and ends as today, and is never
  migrated.
- **Builders and other workers:** relaunched headless at idle, one lane at a time (rollout step 4), by `fleet end` and then
  `fleet launch --headless`, and only with these proofs: quiet, handoffs settled or reconciled, no accepted exact or control
  work (inbox-contract §6), identity rechecked, and every holder proven exited. `pending-delivery`, `exit-unproven`,
  `holder-present`, `busy` and `question-open` wait and are retried; they are never a reason to end.
- **Leads, including the Chief:** adopt at idle, preserving the session id and history. A lead cannot adopt itself while it runs. The Chief
  goes right after the pilot (rollout step 2); other leads go last.
  A person's press does it, or the next relaunch is headless.
- **Order:** see the rollout below. Legacy routing
  is deleted (section 5) only after the owner's reliability gate (section 9) **and** when no session has `inputOwner = legacy`
  (a check of its own, separate from the gate, which measures the fleet only) or the remaining legacy sessions have ended. Until then it is dead-weight code, never a fallback.

**Rollout (owner approved, Dec 13 14:40 PT).** Copilot moves to headless in pieces, per session: each session is all-inbox or
all-legacy, never mixed. Machine by machine is fine.

1. One pilot headless Copilot session from the launch form, Allow all.
2. **The Chief, adopted right after the pilot succeeds** (owner, Dec 13 20:21 PT): it gets the most mail and suffers most from typed-box
   failures. It is person-started, so this is the owner's press (below), never the host's.
3. Reviewers: the readers loop launches them headless.
4. Builders, relaunched at idle, one lane at a time.
5. Other leads, adopted last.
6. Other person-started sessions, adopted when the owner chooses.

The 7-day gate clock (section 9) covers the whole Copilot fleet (steps 1 to 5), so it completes after step 5; the owner's other person-started sessions (step 6) are adopted when the owner chooses, as the 14:40 rollout set.

**Adopting the Chief: the owner's steps** (Eng Q2: the host never ends a person's terminal).

The press comes first, on the live card (owner, Dec 13 21:15: closing the window first would remove the card):

1. Wait until the Chief is idle: no turn running, no question open.
2. In the Windows app or the PWA, on the Chief's **running** session card, press **Adopt into Slipgates**. The card shows
   **Adopting: close the terminal to finish**, with **Cancel**. From this moment new mail to the Chief is held for the inbox, never typed.
3. Close the Chief's Copilot terminal window yourself (or type `/exit` in it). The host recognises that exact process's exit as the
   hand-off, not a session end, and keeps the card.
4. The host starts the keeper and loads the same session id with its history. The card shows the Chief running again, now inbox-owned.
   If the load fails, it shows **Adopting failed** with **Retry** and **End**; it never falls back to typing.

**Cancel** before step 3 puts everything back as it was: the session stays legacy and held mail is delivered as before. A session whose
terminal already closed is offered **Adopt** in the recently ended sessions list (where Resume lives); that press goes straight to step 4.

Mail is not lost. At the press, Quiesce (section 3, step 2) moves every queued item not yet handed off into the inbox, in order and under
the same ids, instead of refusing as `pending-delivery`; only a handoff already in flight settles or is reconciled first (inbox-contract
§6), and only that refuses. From then on mail queues in the inbox and is delivered after the load. For an ended session adopted from the
list, mail queued in its legacy mailbox meanwhile (which never types into a closed session) moves into the inbox the same way.

**Activation as a per-session choice** (agreed with MESSAGING, Dec 13 14:42; accepted by Eng, 14:43). `inputOwner` is the per-session flag
that allows this order, and the legacy and inbox routes never both deliver to one session. r-t activates Copilot's headless
capability, meaning launch plus every inbox route together (inbox-contract §6), but it does not flip every new launch. Each
launch or adoption chooses its launch mode, and `inputOwner` is persisted from that choice before the session is published:

- the launch form gains a **Headless** mode (step 1);
- `fleet launch --headless` serves the readers loop and builder relaunches (steps 3 and 4);
- adoption always produces an inbox-owned session (steps 2, 5 and 6).

A launch that names no mode stays legacy until the owner rules that new Copilot launches default to headless (he did, Dec 15;
fleet launch and the launch forms follow). A host setting
`agents.headless.copilot` (person-only; unstated it follows `agents.enabled`, so on wherever agents are on, Dec 15) admits **new** headless launches and **new** adoptions on that
host (Eng, accepted 14:43). Turning it off refuses only those; it never strands an existing session. Keeper reattach, restart
recovery and an adoption already in progress still complete, and sessions already inbox-owned are untouched. The refusal names
the setting (`agents.headless.copilot is off on this host`), so the owner is not left guessing which key to set. When the pilot
starts, LANE-NATIVE tells the Chief in one message which hosts need the person's edit, so the owner edits once. Claude and Codex
have no headless mode until their adapters qualify (section 9).

MESSAGING's delivery seams need no fleet switch (MESSAGING, 14:55): each keys off `IInputOwnership.InboxOwns(session)`, which
reports the **persisted** `inputOwner`, never whether a runtime is running. The seams are person replies (`ReplyOptions.InboxReply`),
agent mail, stop (`StopOptions.InboxEnd`), adapter answers and runtime state. Per headless session:

- from the moment `inputOwner = inbox` is persisted, every legacy route (doorbell, lanes, typed replies, typed answers, `/exit`
  stop) is closed to the session;
- until that session's inbox host over its keeper is running, nothing is typed:
  - a person reply gets a retryable Busy (`inbox:no-runtime`);
  - agent mail stays Pending in the inbox;
  - answers go through the inbox only;
  - stop uses the keeper's end, or terminates the keeper, never `/exit`.

A pilot with Allow all needs no permission answers (D4). An approval answered through the inbox meets
`AnswerService.InboxApprovalRefusal` before anything is admitted, whatever agent asks (conditions C2, C3): a caller the host cannot
name is refused `answer-requires-person`, and so is a local caller `CallerGuard` classes as `Other` (its answer arrives under an
`untraced:` sender, since an unreadable process chain proves no person); Home Assistant is refused `answer-requires-person` too,
since its service credential proves no person either; one that must be answered at the machine is refused; Allow is refused for a truncated
approval and needs the escaped-command confirmation as a typed approval does; only Deny skips those. Until a route opens approvals
for an agent, every approval is then refused `inbox:answer-unsupported`.

## 5. End of legacy routing: deletion list

Never a fallback for an inbox-owned session; deleted only after the owner's reliability gate (section 9) and the migration.
Inventory: console-input-retirement.md.

- **Typing core:** `Contracts.cs` (`IConsoleInjector` typing members), `GateTrackedInjector.cs`, `Windows/WorkerInjector.cs`,
  `SubmitGuard.cs`, `WorkingIntakeSelector.cs`, `DeafSessionWatch.cs`.
- **Replies:** `ReplyService.cs`, `ReplyService.Clear.cs`, `ReplyService.Handoff.cs` (typed path), `OwnerReplyQueue.cs`, and the
  mailbox-versus-typing fork in `PersonReplyMailbox.cs` (its `null` typed fallback) consumed by `SessionService` reply ingress.
- **Clear and send:** the `sessions.replyClear` capability, `ReplyClearWiring` and composer clearing.
- **Home Assistant ingress:** already retired: `HaReplies.cs` (reply) and the `HaRunning.cs` answerer (`AnswerDelegate`,
  `HaAnswerAudit`) are gone (#7686, HA H3 slice 2), so the migration has no HA dependency left here (Eng, condition d).
- **Answers:** `AnswerService.cs` typed answers. Questions are answered through the runtime's own request (ACP
  `request_permission` and question callbacks).
- **Doorbell and lanes:** `Doorbell.cs`, `IDoorbellComposer.cs`, `CopilotDoorbellComposer*.cs`, `Lite/LaneScreens.cs`, the typed
  route of `Lite/LiteDeliver.cs` and `Lite/LiteReplyGate.cs`, `DeliveryLaneScheduler.Deferrals.cs` screen deferrals.
- **Launch and stop:** console launch in `Launch/LaunchService.cs` (`-i <prompt>`, `SessionConsole`, `LaunchedConsoleSize.cs`),
  and `StopService.cs` typed `/exit`. Stop becomes adapter cancel plus keeper shutdown, then a tree end if needed (no keys).
- **Wiring:** the corresponding registrations in `Program.cs`.

**Kept:** transcript parsing and discovery (read-only files), process-tree end for stop, and the person's own terminal input
(outside Slipgates).

## 6. Questions put to Engineering (answered in section 8)

1. May the Chief adopt person-started sessions, or only agent-launched ones (section 3)?
2. A TUI-held session: is ending the terminal after the person's confirmation acceptable, or must adoption wait until the person
   closes it? MESSAGING still has to test a load while a TUI holder is alive; this design never loads before proven exit.
3. Claude and Codex: adopt later through their headless adapters (Claude SDK resume, Codex app-server thread resume), or relaunch
   only?
4. Remote adoption: through the signed `fleet` path (like `fleet end --target`), or local press only at first?

## 7. Slices (LANE-NATIVE unless noted)

- **A1** The adoption record and state machine in the inbox store (`legacy -> adopting -> inbox`, persisted step), with restart
  recovery.
- **A2** Admission and refusals, and the person's press (app, PWA): `session.adopt`, on a live card (the press comes first, owner Dec 13
  21:15) and from the recently ended list. The adopting card state ("close the terminal to finish") and **Cancel** before the exit. The
  person-started path comes first (owner, Dec 13 20:21: the Chief is adopted right after the pilot): A2's press, A3's exit match and A4's
  load, before the agent-launched path.
- **A3** Quiesce legacy (hold new mail), then the exact recorded process's exit matched as the hand-off, never a session end and never
  a key or a kill for a person's terminal; for a legacy console launch, the stop path's tree end. A holder change or `/resume` cancels.
- **A4** Keeper load: `KeeperLaunch` with `session/load` (MESSAGING: adapter `Load` and live qualification).
- **A5** Fleet row and provenance as an adoption; a new credential.
- **A5b** Continuous holder check from raw lock and process evidence; pause and reconcile on a second holder.
- **A6** Migration driver (Chief/fleet tooling, native verb `fleet adopt`), after r-t.
- **A7** Ingress route-off: the person-mailbox fork, `SessionService` reply ingress and clear-and-send, each moved to inbox
  operations or retired; the HA reply and answer surfaces are retired only, never migrated (Eng, condition d).
- **A8** Waits on the reliability gate (section 9: owner ruling Dec 13 14:05, gate approved 14:08). Only after it passes, delete legacy routing (section 5): a runtime's own parts once, separately from the gate, no session of that runtime is legacy-owned; the shared
  typing core (injector, `SubmitGuard`, doorbell, reply typing) only once the **last** runtime has none (Eng, condition a).

## 8. Engineering's ruling (Dec 13 2026, 14:00 PT)

Accepted. Answers:

1. **Q1, who adopts:** the Chief adopts only agent-launched fleet sessions, by the fleet-end rules (exact launch record, never a
   lead). A person-started session is adopted only by that person's press.
2. **Q2, TUI holder:** the host never ends a person's terminal. As ordered by the owner on Dec 13 21:15, the person presses Adopt on
   the live card first (adoption pending, new mail held), then exits the runtime themselves; the host takes that exact process's exit as the
   hand-off (section 3, step 3), never as a session end, and loads the session only once no holder remains.
3. **Q3, Claude and Codex:** they adopt later through their headless adapters, only when the adapter loads the **same** session
   id with its history. Otherwise they are relaunched at idle under the section 4 proofs. Nothing is ended on a promise.
4. **Q4, remote:** local press first (A2). Remote goes through the signed fleet path like `fleet end --target`, in A6, with the
   same exact-head fences and a same-account check.

Conditions:

- **(a)** A8 deletion is per runtime, and only after the owner's reliability gate (section 9). Typing core shared with Claude or Codex (injector, `SubmitGuard`, doorbell, reply typing)
  stays until the **last** runtime's sessions have no legacy owner. Only Copilot-specific parts are deleted earlier, and each A8
  PR states which. (The Chief tells the owner that Claude and Codex keep typing until their adapters qualify.)
- **(b)** Failure after step 3 shows a visible adopting-failed state, and a person retries or ends it; never a fallback to typing.
- **(c)** A person holder is checked before step 3 **and** before the load, both from raw lock and process evidence.
- **(d)** The Home Assistant reply and answer surfaces are **retired**, not migrated.
- **(e)** No session is ended with a promise of a headless successor.

Order: A1, A2, A3, A4 (with MESSAGING's Load adapter), A5, A5b, A6 after r-t, A7, A8. Each slice is sensitive, under 460
lines, read by two families, and dark until A4 qualifies live. MESSAGING tests a load with a live TUI holder before A5b closes,
to confirm refusal rather than split brain.

**Owner ruling (Dec 13, 14:05 PT):** "Don't delete the typing code until we're sure of the reliability of the new path." The
headless path is built and sessions migrate to it, but the deletion slices (A8, section 5) wait for a **reliability gate** that
Engineering defines and the owner accepts (section 9). Until then the typing code stays as dead-weight code: it is **never** an active
fallback for an inbox-owned session.

## 9. Typing-deletion reliability gate (Engineering, owner approved Dec 13 2026, 14:08 PT)

Measured per runtime: Copilot, Claude and Codex each get their own run.

- **Ownership:** 7 consecutive days on which every fleet session of that runtime is inbox-owned (rollout steps 1 to 5 in section 4; the owner's other person-started sessions join when the owner adopts them). Deletion (A8) still separately needs no session left legacy-owned (section 4).
- **Deliveries:** at least 1000 in the window, at least 50 of them to busy sessions, with zero lost, duplicated or stuck
  (stuck means unacked for over 5 minutes while the target is idle), all from inbox evidence.
- **Recovery, shown live once each:** host restart mid-delivery; keeper crash and reattach; host update, both kinds; adopt;
  end; relaunch at idle; relay drop.
- **Reset:** any failure resets the 7-day clock, which restarts once the fix merges.
- **Approval:** Quality's evidence, Engineering's gate check and the owner's approval, all before any A8 dark-removal PR for
  that runtime opens.

Until the gate passes, typing is dead code for inbox-owned sessions. The first slice that makes a session inbox-owned (L3 for
new headless launches, A4 for adoption) carries a test proving that no typing path (injector, doorbell, reply typing,
clear-and-send) acts on an inbox-owned session.

**Owner ruling (Dec 13, 14:24 PT, clarified 14:29):** "I want copilot fully moved over and reliable before doing Claude or
codex." No Claude or Codex adapter work happens before Copilot's headless activation (r-t). Once Copilot is switched on and in
its reliability period, MESSAGING may build the Claude and Codex adapters while Copilot's gate runs, with Copilot fixes always
first. Claude and Codex sessions stay on typing until their own adapters qualify.
