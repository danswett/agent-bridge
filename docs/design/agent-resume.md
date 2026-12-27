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

## State: resume stays on HOLD

`fleet.resume` is in main (#4325, #4360), but **the default-empty role list keeps it off and nobody should turn it on**:

- **Built (#4460): the launch field and app tick can mint the required scope.** A person's new supported session with
  `agentScope: read+reply+launch` reaches `AgentCredentials.PrepareScoped`, which mints that scope at depth 0 after the
  combined `agents.enabled` / `agents.launch.enabled` check. Unticked sessions get `read`, fleet workers `read+reply`,
  and adoption at most `read+reply+launch` (#10155). `agents.issue.launched` is still unused. The tick grants no lane isolation.
- **The owner's "own lane" limit is NOT enforced.** Owner decision, Nov 24 (about 08:15 PT, slipgates-fleet
  `docs/owner-decisions.md`): the owner chose "Leads only (Recommended)". The meaning, as relayed there: the Chief, Engineering and
  Quality leads may resume sessions in their own lane; builders may not. The host checks no lane: a caller that passed every other check could resume any eligible fleet worker.
- **Built since:** a person's launch can name a coordinator role (`coordinatorRole`, the app's Role box, #4433).
  **Not built:** a trusted launch path that records a worker's lane (draft #4517 checks a lane but is blocked, since no production launch path records one;
  merging it alone would not lift the HOLD).
- **HOLD** (Chief ruling relayed on #4318, Nov 29): `agents.resume.roles` stays unset/empty until trusted own-lane enforcement
  exists. Nobody supplies an enabling step. `fleet.resume` does not read `agents.launch.enabled`; switching launch off
  does not revoke an existing scoped credential or serve as a resume barrier.

The Nov 23 decision above, on which coordinators may resume, is narrowed by the Nov 24 decision.

## What it is

One host operation, `fleet.resume {version:1, request:<uuid>, session:<full uuid>}`, on the agent's local pipe, beside
`fleet.end` (same pattern: a live agent session credential with `read+reply+launch` scope at depth 0; `fleet.end` admits an adopted caller (#10155), resume does not; never a
script, the app or the CLI). It resumes the session **in place**: the same session id, the same folder and worktree, so its
open pull requests stay attached. It is the host's existing resume path (`ISessionResumer.ResumeAsync`, the one a restore
after a reboot uses), so every check a resume already meets still holds: agent-ha-bridge, `launch.enabled`, held discovery,
a folder-trust question waiting, the folder still approved, one launch at a time.

## Who is a coordinator (by recorded role, never by name)

The launch record (`LaunchProvenance`) keeps a role only when a PERSON's launch names `coordinatorRole`; the worker `role`
a launch may carry (which narrows MCP servers) is not recorded. A person-set host setting, `agents.resume.roles`, lists the
role names that count as coordinators on this machine. A caller is a coordinator only when its own session's launch records
carry one role and that role is in the list. The default is an empty list, so resume is off until the person lists the roles
(fail closed; setting `agents.resume.roles` is the owner's step, on HOLD, see above); a caller with no recorded role,
including one a person launched without `coordinatorRole`, is refused. No name, title or fleet-name lookup is ever used.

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
It stays on HOLD until trusted own-lane enforcement exists.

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
6. **Receipt.** `{request, outcome: resumed | refused | failed | unconfirmed, reason?, sessionId?}`. Closed reasons reuse the fleet set
   (`scope`, `policy`, `kill-switch`, `bad-argument`, `audit-unavailable`) plus `running` and `busy`; a resume whose start turn
   never came (nothing started) is `failed` / `queue-timeout`; any other launcher failure is `unconfirmed` / `failed`.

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
- **`agents.resume.roles` is the owner's step, on HOLD (see above):** empty (the default) means resume is off.
- **No new coordinators:** a coordinator session is only ever started by a person (owner decision, item 2).

## Defaults taken (owner CHANGE if wrong)

- A running session is refused rather than restarted (the decision says "resume or restart an existing session"; restart is
  stop (#2741) then resume, two audited steps).
- Coordinator roles come from the person-set `agents.resume.roles` list (empty = resume off); the host has no other
  source of a role today (see above).
- Sessions only a person launched stay out of reach (R10: "refused for person-launched-only").
- The MCP wrapper `resume_agent_session` and agent CLI `fleet resume` are thin doors over `fleet.resume`
  ([wire arguments and unchanged HOLD](../protocol/local-pipe.md#fleetresume-4318)); neither enables resume policy.

## Where it runs, what happens when the node leaves, where state lives

The host on the machine that owns the session (one machine; nothing crosses machines). A resume is one request and
nothing is saved to run it later. It has no durable intent row (rule 5): its audit row is written after the outcome, so a
request that a host stop interrupts may have none. State: the launch record and audit log in the host's own folder, as
for launch and stop, and the host's restore record, which holds the settings a resume uses.
