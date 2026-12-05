# Agents resume an existing session in place (design)

Closes [#4318](https://github.com/danswett/agent-bridge/issues/4318) (program C, slice C4).
Companion to [#2741](https://github.com/danswett/agent-bridge/issues/2741) (an agent ends a session an agent started)
and [host-launch.md](../host-launch.md).

**Owner decision, as recorded in the Fleet register (docs/owner-decisions.md, "Nov 23, owner, coordinators may resume or
restart existing sessions (about 19:52 PT)"):** the owner answered "Yes" to the Chief's proposal: "(1) any coordinator, SRE
included, may resume or restart an EXISTING session, and may launch builders for its own lane within the shared builder cap
(26); a launch log and the cap prevent double launches. (2) NEW coordinator sessions still need the owner's direct approval.
(3) A resume option is added to the launch tooling, so in-place restarts never need the owner." The record adds: the native
launch path only (program C4), "no ps1 investment"; it "supersedes SRE's 'never launches' rule for the resume and restart of
EXISTING sessions ONLY; it does not let SRE launch new sessions or coordinators."

**Scope guard (Engineering Lead R10):** the decision covers COORDINATORS only (leads, Quality, SRE, the Chief), not every
agent. A builder or any other agent stays refused, as agent-launch-scope.md's `resume` row says today. This change therefore
narrows that row (and the grant-launch refusal in `FleetLaunchGrant.cs`, which stays: a launch request never carries
`resume`) instead of lifting it: only the new `fleet.resume` op, and only for a coordinator caller, may resume.

## State on main (December 5, 2026): local operation, not fleet recovery

`fleet.resume` is in main ([#4325](https://github.com/danswett/agent-bridge/pull/4325),
[#4360](https://github.com/danswett/agent-bridge/pull/4360)); this does **not** make remote recovery usable:

- **Built (#4460): the launch field and app tick can mint the required scope.** A person's new supported session with
  `agentScope: read+reply+launch` reaches `AgentCredentials.PrepareScoped`, which mints that scope at depth 0 after the
  combined `agents.enabled` / `agents.launch.enabled` check. Unticked sessions get `read`, fleet workers `read+reply`,
  and adoption at most `read+reply`. `agents.issue.launched` is still unused. The tick grants no lane isolation.
- **The owner's "own lane" limit is NOT enforced.** Owner decision, Nov 24 (about 08:15 PT, slipgates-fleet
  `docs/owner-decisions.md`): the owner chose "Leads only (Recommended)". The meaning, as relayed there: the Chief, Engineering and
  Quality leads may resume sessions in their own lane; builders may not. The host checks no lane: a caller that passed every other check could resume any eligible fleet worker.
- **Coordinator role recording is on main:** [#4433](https://github.com/danswett/agent-bridge/pull/4433) added a
  person-only `coordinatorRole` launch field and app Role box. It is separate from the "May start agents" tick and scope
  added by [#4460](https://github.com/danswett/agent-bridge/pull/4460).
- **Own-lane enforcement is not on main:** [#4517](https://github.com/danswett/agent-bridge/pull/4517) adds the check,
  but no production launch path records a trusted lane. Script fleet launches have no coordinator role; agent grant launches
  do not have fleet provenance. A script-supplied role is not a trusted lane.
- **No remote resume channel exists:** the operation accepts only a local live session credential. There is no `fleet resume`
  CLI verb, remote sender or receiver; the signed fleet action verifier accepts only launch and end. A PowerShell wrapper
  alone cannot safely route this operation or impersonate the coordinator on another host.
- **Dead leads are not eligible targets:** only fleet-launched workers qualify. A person-launched coordinator, including one
  with `coordinatorRole`, is refused with `scope`; recording its role does not change that provenance.
- **Chief S24 lifted the Nov 29 HOLD on `agents.resume.roles`** in the December 1, 20:30 PT assignment.
  That releases the administrative hold, not the missing implementation or existing authorization checks. No machine setting
  alone enables the requested dead-lead recovery. The owner-controlled list is per machine, exact case-sensitive recorded
  role names, for example `["chief","engineering-lead","quality-lead"]` if those are the names the person's launches recorded.
  Empty remains off; setting it neither assigns roles to old sessions nor supplies lanes, scope or a remote route.
- **The agent launch switch is not a resume barrier:** `fleet.resume` does not read `agents.launch.enabled`;
  switching launch off does not revoke an existing scoped credential.

The Nov 23 decision above, on which coordinators may resume, is narrowed by the Nov 24 decision.

## What it is

One host operation, `fleet.resume {version:1, request:<uuid>, session:<full uuid>}`, on the agent's local pipe, beside
`fleet.end` (same pattern: a live agent session credential with `read+reply+launch` scope at depth 0, not adopted; never a
script, the app or the CLI). It resumes the session **in place**: the same session id, the same folder and worktree, so its
open pull requests stay attached. It is the host's existing resume path (`ISessionResumer.ResumeAsync`, the one a restore
after a reboot uses), so every check a resume already meets still holds: agent-ha-bridge, `launch.enabled`, held discovery,
a folder-trust question waiting, the folder still approved, one launch at a time.

## Who is a coordinator (by recorded role, never by name)

The host records a person's `coordinatorRole` at launch in `LaunchProvenance`; the worker `role` field and the display name
are not coordinator authority. The person-set host setting `agents.resume.roles` names the coordinator roles on this
machine. A caller is a coordinator only when its own session's recorded role is in that list. The default is an empty
list, so resume is off until the person lists the roles (fail closed; setting `agents.resume.roles` is the owner's per-machine step, see above); a caller with no recorded role, or one launched by a
person without a role, is refused. No name, title or fleet-name lookup is ever used.

A role is recorded only by a PERSON launch. The owner decision above, item 2, says NEW coordinator sessions still need the
owner's direct approval and only EXISTING sessions may be resumed or restarted, so a launch by an agent or a script that
carries `coordinatorRole` is refused, and an agent's launch of a new session records no role. The one way a role survives an
agent's action is the same session resumed in place, which keeps the role its own earlier record carries (also across a
reboot restore). A session can never set or raise its own role. Each is a test.
The roster's `sessionRole` (#4745, [v1-launch.md](../protocol/v1-launch.md)) is a separate field: it reads `lead` for a session
whose record carries this role, and a launcher may say only `one-shot`. Nothing here reads it, and it makes nobody a coordinator.

A person's Resume from Launch records no role, and the session then has none: its records no longer agree on one.

**Known limit:** the role is checked on the CALLER only. A session with no recorded role cannot resume others. The session
being resumed needs no role. It can be resumed only if all of these hold: every launch record for it is a fleet launch bound
to a process; no launch record that rule 1 counts as unfinished stands; the host still holds the settings it was launched
with; it is not running, not the caller's own and not excluded; its workspace is still approved; and the launcher accepts
it. The host holds those settings while the session lives and while a restore is owed after a reboot or crash (in memory
and in its restore record), and otherwise drops them 60 seconds after it sees the session gone
(`RestoreRecorder.GoneKept`). A host restart reloads the settings of every session in the last restore file, live or owed.
If the new run never sees that session running, those settings can stay until the next restart, or until the bound on
launches not yet seen (256) clears them, even once the session is judged ended. If it sees the session running and later
gone, the usual 60-second drop applies. Where the host holds none, the resume is refused and the owner resumes the session
by hand.
**The default-empty `agents.resume.roles` still refuses callers with `policy`, including scoped sessions.**
It must remain off until trusted own-lane enforcement is usable.

## Rules (each is a test)

1. **Provenance, not a name.** Only a session the host's own launch record shows an agent started through the fleet route
   (`LaunchProvenance`, every record for the session `Grant == "fleet"`). Unlike stop, the process is gone, so the record is
   matched by session id alone (a new `WasFleetLaunched`); an unfinished or unreadable record refuses (fail closed). A
   record is unfinished from before the process starts until it is bound to it. If the host stops in between, it stays. It
   also stays, with no host stop, when a started resume never registers its session (a failed launch releases only a new fleet
   launch's reservation, which a resume does not take). Every later `fleet.resume` of that session is then refused (`scope`). An unfinished record with no session id yet (a new Codex
   launch) refuses every resume (`policy`), since the caller's role cannot be read either.
2. **Refused:** an unknown id; a session only a person launched; any session another person's host record names (nothing
   crosses people: this host's record is one person's); a derived (16-hex) id; a session already running (`running`; no
   force, no kill-and-restart, stop it first); the caller's own session; a kill switch, read-only host, excluded caller or session (selected by its id) or excluded workspace (the lists fleet.end honours), or a workspace not approved.
2a. **Own lane (owner decision, leads only).** A coordinator resumes only workers launched by a coordinator of its own ROLE. At launch the host
   records, on a fleet worker launched by an agent session, the launching coordinator's recorded role (the lane), never its session id, so a
   one-for-one successor with the same role keeps its workers. A resume keeps the lane it already had. `fleet.resume` refuses with `lane`
   (and an audit row) a worker whose recorded lane differs from the caller's role, and a worker with no recorded lane (a launch by a person or
   a script, or an older record), fail closed. A worker launched on another machine's grant records none here, so it is not resumable here.
3. **The caller widens nothing; a resume can still be wider than the original (see Known limits).** The resume uses the settings the host recorded when the session was launched
   (agent, profile, model, effort, context, and permissions as launched), plus the machine's current `extraArgs` (Known
   limits), never anything the caller supplies. A setting the machine no longer offers falls back to its default, and settings that cannot be read refuse the
   resume. The "Ask permission only" rule in agent-launch-scope.md (lines 29 and 33) is a design-document line for NEW agent
   launches, not an owner decision; the owner decisions run the other way for fleet sessions (Fleet register, Nov 21, 12:47
   PT: "every fleet launch is `Allow all`"; Nov 15: every launched session explicitly uses `Allow all`; pipeline-rules.md
   line 93). So a resumed Allow-all builder stays Allow-all and can work unattended; a session launched under Ask resumes
   under Ask.
4. **No double launch (live-limit slot NOT built).** A session already running refuses (`running`), the launcher's one-start-per-session guard and
   single-launch gate hold, and one request id resumes once. **Known limit (follow-up):** a resume does not yet take a slot
   under the host's live agent-launch limit; the shared builder cap (26) is the dispatcher's, outside the host.
5. **Logged and audited (durable intent row NOT built).** An audit row under the agent's principal and chain (`fleet.resume`:
   session, outcome, closed reason code) is written for each request the handler evaluates. A repeat of a request id returns
   the remembered first answer (the host keeps the last 256) and writes no new row; each retry after `busy`, and each
   malformed request, writes one. If the row cannot be written there is none: a refusal is still returned, and any other
   outcome is first returned as `unconfirmed`, `audit-unavailable`; the repeat then returns the outcome the resume really
   had, still with no row. The handler writes no log line of its own, not even
   for that failed write, so for a request it refuses before the launcher the row is the only record, and without it nothing
   records the refusal (a caller with no live agent session credential is refused earlier, at the pipe, which logs it and writes
   no such row). A repeat resumes nothing twice while it is remembered; after a host restart a session still running refuses.
   (No durable intent row: the resume is not an op the gate audit knows; a follow-up if Quality wants it.)
6. **Receipt.** `{request, outcome: resumed | refused | unconfirmed, reason?, sessionId?}`. Closed reasons reuse the fleet set
   (`scope`, `policy`, `kill-switch`, `bad-argument`, `audit-unavailable`) plus `running`, `busy` and `lane`; a launcher failure is
   `unconfirmed` / `failed`.

## Known limits (not built in this change)

- **Rule 4's live-limit slot.** A resume does not take a slot under the host's live agent-launch limit: that gate is tied to the
  person-launch policy and is a follow-up. Double launches are still prevented (a running session refuses, one start per
  session, one request id resumes once); the shared builder cap (26) is the dispatcher's, outside the host.
- **A resume is not checked against the fleet launch caps.** The fleet admission check is skipped for a resume, so it can take the
  machine past its live fleet cap. Once registered it counts toward the live and hourly caps for later new launches.
- **Rule 5's durable intent row.** A repeat of a request id is answered from memory; after a host restart the session is simply
  running, which refuses. Not an op the gate audit knows; a follow-up if Quality wants it.
- **MCP servers can be wider on a resume.** The recorded settings hold no launch `role` (`RestoreLaunch`), and the resume
  request carries none, so a direct Copilot worker that was launched with a role is resumed without the
  `launch.workerMcp` narrowing: the host passes no MCP disable arguments.
- **Extra arguments can widen a resume.** It passes the machine's current `launch.agents.<id>.extraArgs`. Arguments outside
  the restore allowlist refuse the resume, but `--add-dir <directory>` passes for Copilot, Claude and Codex, although a
  fleet-route launch requires `extraArgs` to be empty.
- **The agent worktree check is not run again.** A resume reuses the session's folder; the check made on a new agent launch's
  worktree is not repeated.
- **Sessions with no recorded role cannot call `fleet.resume`.** As targets they need no role (see "Who is a coordinator");
  the default-empty coordinator role list keeps resume off even for scoped sessions.
- **Older workers have no recorded lane:** the own-lane check refuses them even if a scoped coordinator can call it.
- **`agents.resume.roles` is the owner's per-machine step (see above):** empty (the default) means resume is off.
- **No new coordinators:** a coordinator session is only ever started by a person (owner decision, item 2).

## Defaults taken (owner CHANGE if wrong)

- A running session is refused rather than restarted (the decision says "resume or restart an existing session"; restart is
  stop (#2741) then resume, two audited steps).
- Coordinator roles come from the person-set `agents.resume.roles` list (empty = resume off); the host has no other
  source of a role today (see above).
- Sessions only a person launched stay out of reach (R10: "refused for person-launched-only").
- The MCP wrapper (`resume_agent_session`) follows with the .NET server port; it is a thin wrapper over `fleet.resume`.

## Where it runs, what happens when the node leaves, where state lives

The host on the machine that owns the session (one machine; nothing crosses machines). A resume is one request and
nothing is saved to run it later. It has no durable intent row (rule 5): its audit row is written after the outcome, so a
request that a host stop interrupts may have none. State: the launch record and audit log in the host's own folder, as
for launch and stop, and the host's restore record, which holds the settings a resume uses.
