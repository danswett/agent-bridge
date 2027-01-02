# How the host launches sessions

## .NET first-run PATH protection

Every launch and resume overlays `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0`, regardless of
the machine's inherited setting. Isolated .NET homes must not append their tools
directories to the persistent user PATH.

Startup and `host.status` check the inherited process PATH and Windows' combined
machine/user PATH. More than 30,000 characters or foreign `.dotnet\tools` entries
produce a **PATH overflow** warning in the log and app host status; a TPM
`0x80090030` startup error includes the PATH check too. Diagnostics expose only a
closed startup health code, never PATH contents. Registry-read failures are explicit.
Nothing repairs PATH automatically: remove stale/duplicate foreign tools entries
in Windows Environment Variables, preserve `%USERPROFILE%\.dotnet\tools`, set
the first-run guard for isolated homes, then explicitly restart the host and start
fresh agent sessions.

## Showing a session window

`sessions.window.show` advertises `session.window.show { id }`. The local app or a
remote device with a current person pin may show that session's console on the host
machine; agents, scripts, host/service peers and unpinned relay devices cannot.
Discovery supplies both PID and creation time, checked again by a disposable console
helper. The serving host never attaches to the agent console; WorkerInjector is unchanged.
Missing or changed processes are refused; failures are explicit. `shown` may include a
reason when Windows refused foreground activation: select the visible window in the
host machine's taskbar. No terminal output is streamed.

## Host CLI: read launch status

`agent-bridge-host launches status --request <guid> [--json] [--profile <name>]` reads
one request; `launches list [--since <minutes>] [--json] [--profile <name>]` lists retained
results (default 15 minutes; range 0-43200). Both use the same-user local pipe, never act.
Fields: `request`, `outcome`, `session` (16 lowercase hex or null), `permissions`
(`ask`, `allowAll` or null), `registered` (live full-ID match, never name), `time`.
Status exits: 0 started/registered; 3 unknown; 5 refused/failed; 6 unavailable/invalid
(stderr stage/reason); 7 accepted but not confirmed registered, including busy; bad args 2.
List exits 0 on a valid list. The private, atomic `launch-status/results.json` retains
128 content-free results and the HA caller UUID mapping through late registration.
Unexpired outcomes are never evicted: capacity rejects the new row with a host-log warning;
only rows at least 15 minutes old expire. Records are principal/request keyed; an ambiguous
UUID query returns unknown. Invalid status records are logged, never abort launch completion.
Corruption reads empty with a log warning. Deduplication, provenance and authorization
are unchanged; unknown never authorizes a relaunch.
The launch ledger retains used request IDs for 30 days (4096 entries). It never refuses a launch for being full (owner, Dec 14, 2026): at capacity the oldest finished outcome becomes a used ID early, then the oldest finished ID is forgotten, each with a host-log line. Queued, launching and intent-held IDs are never dropped; a forgotten ID sent again launches again.

## Opt-in one-shot Copilot launches

`session.launch` accepts `oneShot: true` for a new direct Copilot session with a
prompt, only when `launch.options.agents[].oneShot` advertises support. It selects
Copilot's non-interactive `-p` mode and `--no-ask-user`; ordinary launches remain
interactive. Agency, Claude, Codex, resumes, transfers, `fleetName` and configured
`extraArgs` are not supported in this mode; `fleetName` is refused before a process
starts because a completed turn may never be listed for naming. Local-agent options
do not advertise this mode while their launch route is held. This is not a host stop-on-idle timer: the CLI
exits itself when the turn ends.

The launch follower uses fresh unblocked transcript activity instead of an
interactive-ready screen, including after process exit. Discovery still retires
exited sessions normally, without a synthetic live registry entry or a stop.
The retained launch outcome stays `started`; a status read can correctly show
`registered: false` once the session has exited. This does not certify the work
or verdict delivery, nor does it suppress actual agent errors.
Provenance retains the known launched process even without discovery; a running
launch is still followed for discovery's process binding. An undiscovered exit
leaves no unfinished record to block an ordinary resume.
Once proved, launch stays `started` even if later transcript reads fail or show a
question. Transcript proof is not registry registration: a running undiscovered
process keeps its pending-launch discovery exemption until it registers or
following ends.

Reviewer activation and role defaults remain **held**, pending a separate
delivery/completion gate and an authorized canary. Neither the fleet wrapper nor
`-BriefRole reviewer` selects this mode yet. The follow-on gate must require a
verdict send to Quality returning 0 (delivered) or 6 (accepted in Quality's durable
queue), and a verdict handoff file before exit; any other result or no send must
keep the reader alive and flag the failure. A prompt instruction alone is not
that gate. Builders and standing leads remain interactive by default.

## Remote launch route

`session.launch` and `launch.options` ([contract](protocol/v1-launch.md)) start or resume an
agent session from another device, the way agent-ha-bridge's launch card does. A session from
another machine is a launch too: [host-transfer.md](host-transfer.md). Home Assistant cards no
longer launch, and they are no host launch route: the native connector is retired (#7684, it never
starts), so a Home Assistant card's status comes only from a machine still running the legacy
agent-ha-bridge daemon (HA retirement H3, #7686). Launches draw their
settings from the profile's `config.json` ([host-config.md](host-config.md)). The code is
`src/AgentBridge.Host.Delivery/Launch/`.

A launch sets no Home Assistant address in the agent's environment, and `homeAssistant` settings
never refuse a launch (HA retirement H3, #7686). Credential-issuance and process-start
errors log only the exception type, never its potentially credential-bearing message.

Every launch also sets `CLAUDE_CODE_ENABLE_PROMPT_SUGGESTION=false`, replacing any inherited
value, so Claude Code does not show its grayed-out prompt suggestions in the sessions the host
starts. The host types replies and lane messages into that box, and a screen read returns a
suggestion as words, with no faint mark to tell it from a draft, so a suggestion held delivery
as `composerNotEmpty`
([Claude Code docs](https://code.claude.com/docs/en/interactive-mode#turn-prompt-suggestions-off)).
The variable wins over a person's `promptSuggestionEnabled` setting. A Claude session the host
did not start keeps the person's own setting.

## Home Assistant launch busy holder

*Historical: retired by HA retirement H3 (#7686).*

The connector's production busy gate has a named `HaConnectorOptions.LaunchHolderTimeout`
(10 minutes by default, longer than the normal 60-second registration answer).
On its first launch pass at or after that age it releases a stuck turn exactly once.
A normal completion gets one pass of publication grace; failed control refresh or
outcome-note publication cannot hold the gate forever. A late completion retains its own outcome but cannot
release a newer holder or overwrite that holder's Starting note.
Unsettled dispatched requests stay tracked independently of busy ownership, including
completions awaiting note publication. Pausing and resuming the same connector preserves
their pending outcomes; a fresh connector still marks abandoned requests unconfirmed.
Each busy refusal and each expiry writes one `host.log` line naming the holding request
id, agent, configured folder label and monotonic age in seconds; no prompt, credentials,
full working directory or session text is added.

This releases only the connector's busy turn: it does not cancel or retry the underlying
launch, prove it failed, answer a trust question, or change the launcher's start lock.
Existing busy answers, press ordering and launch-request deduplication are unchanged.
Agent launches now wait for a start turn in `LaunchService` (`LaunchStartQueue`,
[native-launcher.md](design/native-launcher.md) 4.1); that queue and its `queue-timeout` are separate from this busy turn.
Fleet launches still pass through the HA launch route; its retirement is tracked in
[HA retirement](https://github.com/danswett/agent-bridge/issues/5434).

## Terminal process isolation

For incident triage, see [Distinguishing a terminal-wide incident from a host incident](runbooks/session-terminal-crash.md).

Windows launches, restore and `fleet.resume` use `conhost.exe -ForceNoHandoff`, never shared Terminal.
Fake-process launch-flow coverage pins all three routes' pre-start production command planner
to the dedicated conhost command. Separate planner tests pin visibility and exact native and
npm/batch client commands for both visibility settings. Neither test runs the Windows process
creation path or qualifies live process isolation.
The bootstrap authenticates both pipe ends, preserves commands/cwd/environment/titles, and suspends the client until its startup record is published.
Pipe connection waits never lock discovery; only client creation through startup-record publication delays a scan, without locking existing session state. Console exit cancels startup, with no fallback.
Machine setting: `launch.hiddenConsole` (default true; a person at the machine can run `agent-bridge-host config set launch.hiddenConsole false` and restart the host for visible consoles). CLI sign-in stays visible.

The bootstrap holds an unnamed, non-inheritable kill-on-close job until its entire job
empties, not merely until its launcher exits: Agency/Copilot may hand off to a child.
Closing the console or terminating its bootstrap kills all members, including detached
descendants. The existing guarded `session.stop` still targets the agent process alone.
The session-long bootstrap runs from a content-addressed runtime copy under the user's
local `AgentBridge/session-console` cache, outside the installed package. The app updater
neither holds nor ends this copy; existing package-process guards are not bypassed.
Uncapped consoles and headless keepers (`agent-bridge-host keeper`) start from the same copy, so their
running image does not hold the installation; each keeps its version until its next start. An update
still waits for every headless keeper to be between turns, then suspends them and the new host resumes
their sessions ([inbox-contract.md](protocol/inbox-contract.md) §7.6): a busy keeper delays it, never
interrupted. A person's Update press waits for turns only up to its bound, then goes on: a keeper still in a turn that runs
outside the installation is left running (it registers again with the new host), while one running from the
installation, or one whose image cannot be read is suspended over its turn and asked to
end, and the new host resumes it (#9043). The stopping host keeps a record of every keeper and its open turn
(`update-turns.json` in the inbox folder, replaced at every stop, kept only once the stop goes ahead); the next
host reads it once and says, in its log (`[keeper-update-turn]`) and to the account's devices, what became of
each keeper: the same process connected again (and whether its turn is still open), resumed under another
keeper (the turn did not carry over; its outcome unknown), not yet resumed, could not be resumed, silent (its keeper has not connected again and is not proven exited: it may still be running, its turn's outcome unknown), or gone
(resume it from Launch). No receipt is touched; an abandoned stop says nothing (#8396). The app installs only once every such keeper running anywhere under the installation root (`current\` or any slot; #10398) has exited; one still running past its keeper wait (its host crashed or never got the Stop) refuses the install, so a live turn is never ended without a resume record (#10128). A copy already in the cache is used only when every file matches its source's SHA-256 (#8717),
so a copy cut short, partly deleted or altered at the same length is moved aside and copied again. The host
hashes a copy once per process, then holds every file open shared only for reading until its package changes,
so on Windows the verified copy cannot be written, deleted or moved while that host may start it; other
platforms hash it at every start. When the copy cannot be prepared, a capped launch refuses,
while an uncapped console or a keeper starts from the installation and logs one line, and then blocks app
updates while it runs.
Runtime copies contain no launch prompts or credentials. On Windows, preparing a new copy prunes idle versions;
loaded images and startup leases protect live versions, and abandoned staging ages out after an hour.
The job and its accounting live only in that machine's bootstrap: a host restart leaves
it running; losing the machine ends it. No machine is a fleet-wide state owner.
Membership is atomic at process creation, with no breakaway. Per-machine
`launch.sessionCaps` accepts `cpuPercent` (0-100) and `memoryMiB` (0-2147483647);
0/omitted means no cap, the default until measured. CPU is a job-wide hard cap and
memory is the job's total committed-memory limit. Invalid settings turn launching off.
Settings apply at host startup; no setting is changed automatically. A failed bootstrap
closes only its own console, never falls back to Windows Terminal
([owner scope](https://github.com/danswett/agent-bridge/issues/5047#issuecomment-7335203941)).
Show-window controls and hidden-console injection qualification remain separate work.
Daemons keep the job/console alive after the agent exits. Until whole-job stop/Show window ships,
a person must close the console or end its bootstrap at the machine; hidden leftovers require the latter.
Fixtures cover caps validation, bootstrap publication and simulated handoff, not native job membership,
limit enforcement or descendant teardown; those still need bounded Windows qualification.
An unavailable console runtime refuses launch with host-installation repair guidance, not prompt-shortening advice.

## Fleet launch provenance

The host's fleet launch route persists `grant: "fleet"` in `launch-provenance.json`
before dispatch, then binds it to the discovered session and exact process/start time.
Ordinary launches and older unattributed records never acquire that grant. Origin
proof survives reopening the store, but conflicting person/process records, unfinished
launches and corrupt storage fail closed. Names and caller-supplied fields are not proof.
One exception keeps headless launches from blocking every end on the host: a headless launch whose keeper
has not yet named its session (up to the 10-minute follow, or while a running keeper stays unnamed, which the host bounds: see inbox-contract.md §6)
does not refuse a session whose exact process another record already binds. A headless record binds only a
session whose process runs under its own keeper, so it cannot be that process. It still refuses every
process no record holds, so the keeper's own registered but unbound Copilot is never adopted or ended as a
worker. Reads by session alone (fleet launch, role, scope, `--chief-override`) still refuse in that window.
Any other unfinished launch with no session yet is treated the same way once no follow can bind it: one an earlier
host run prepared (nothing resumes it after a restart) or one older than the 40-minute longest follow window.
Such a row stays, so the process it may have started is never adopted, but it no longer refuses every worker on
the host, nor any session's read by session alone, since it can never name one (a row left by a launch
interrupted on Nov 22 had silently stopped every `--end-when-idle` and reviewer idle end, and every resume).
This reconciles the predecessor provenance work for
[agent stopping](https://github.com/danswett/agent-bridge/issues/2741) with the current
host-owned fleet grant; it does not itself enable fleet launch admission.

The same record keeps each launch's `depth`, and the session's credential is issued with it: 0 only
for a person's new session, or a resume of one whose every record says 0; anything else, and anything
unknown, is 1 ([agent-launch-scope.md](design/agent-launch-scope.md) §4).

Stopping (#2741): `fleet.end` with the all-zero grant id ends a session with no grant, only when
`IsFleetWorker` holds, that is, this launch record shows an agent started this exact process through the
fleet route. A person-started session, no record, an unfinished or unreadable record, a derived (16-hex)
or unknown id, a held host, a kill switch or an excluded workspace refuses (`scope`, `policy`,
`kill-switch`) before anything is typed. The same gates apply as for a grant: one press, never
`person-required` confirmation, audited under the agent's principal. The plain `session.stop` stays
person-only. A no-grant end naming another host (`--target`) is sent by this host with the caller's signed
subject, and the target applies these same rules to its own launch record ([fleet-grants.md](design/fleet-grants.md), G10).

Who may call: the caller must be a live agent session credential with `read+reply+launch` scope at depth 0,
adopted or not (#10155; the same subject check as a granted launch). A `read` or `read+reply` caller is refused
`policy` whether `agents.restrictions` is on or off, for a local end and one sent to another host alike (#10240); a batch end by record refuses it before reserving any Standing entry, so nothing leaks (#10262). The one exception is the Chief (#10503): a live session that a person's launch recorded in the role `agents.chiefRole` names, running as that launch's lead, may end by record at whatever scope its launch gave it, with restrictions on or off, here or sent to another host of the account. Each such end writes a `fleet.end.chief-override` row first, and the role is read again before dispatch (and before and after signing a sent one), so clearing `agents.chiefRole` revokes it. `--chief-override` from anyone else is refused `policy` with a refused row. No agent can make itself the Chief: only the person sets `agents.chiefRole` or seats a session with the app's **Make Chief** tap, and an agent's launch records no role. The seat (`chief-seat.json`, one holder) replaces the person's launch once it exists; it holds the incarnation it seated (the launch-recorded process, never a one-shot), so a resumed session is not the Chief until a person seats it or the Chief hands it on, except that when this host itself resumes or re-binds a session it launched (an app update's or stuck-turn headless resume, or its keeper reconnecting after a host restart, proven by that launch's keeper), the launch record and any seat on that session follow the new process (owner decision Dec 31, 2026 22:05 PT: the person pressing Make Chief is the authority). A person's **Make Chief** press also seats a live session in an approved workspace whose launch record here was lost or no longer names its process, recording that incarnation as it seats it, unless any record of it says one-shot or a non-lead role; an agent's handoff gets no such fallback; the Chief moves it by launching its successor with `--role` set to that role, which writes `fleet.chief.handoff` rows; anyone else's launch moves nothing, and an unreadable seat means nobody is the Chief. Phase 1 is grantless (owner, Dec 15, "don't make it overly
restrictive"): any such session may end any session on this host whose process the host knows, whoever started it. No launch
record, role, display role, standing, workspace or provenance is asked for, and uncommitted or unpushed work does not refuse it.
The only guard is a working (mid-turn) session: it is refused `working` unless the end says `force` (`fleet end --force`). A
forced end, or one of a session that is waiting, asking, holding background work or has an occupied input box, is ended without
typing into it (the process is ended, as for one asking); an idle one has `/exit` typed first, as before. A hung or errored
session an agent launched is recovered on its launch record (below); one with no record is ended as a forced end. Every end is
audited (intent, then terminal row, naming the caller, the session and its process). It cannot end its own session, and the
kill switches (`agents.enabled`, `launch.enabled`, read-only) still refuse.

The host's own idle end (`agents.endWhenIdle`) keeps its stricter rules: work is never ended over by it. It reads git in the
session's folder, once per request, and does not end on uncommitted or untracked files (whatever `status.showUntrackedFiles` says), a stash, a commit
on any local branch that has not been pushed, a local branch with no upstream, or git that cannot be read
or does not finish, pipes included, inside one 5 s deadline for the whole check (the git process tree is killed, and the refusal is the answer).
A folder git itself says is in no repository (exit 128, "not a git repository") has no git work to lose and is not refused for it
(Chief ruling, Dec 15: reviewers run in a plain workspace folder); any other git failure still refuses. Its result keeps the one code
`policy`, but the host log names the check behind it, for example `end when idle: … kept (policy: stash)`: `settings`, or for work
`uncommitted`, `stash`, `unpushed`, `upstream-gone`, `no-upstream`, `head-unproven` and `git-unreadable`. A `fleet end` refused `policy`
(the wire keeps the one code older clients know) is logged the same way, for example `fleet end 2837ae68: refused policy (settings)`; its
checks are `settings`, `caller-credential`, `caller-scope` (a caller whose credential is not a session's, or, with restrictions on, is
nested, adopted or lacks the launch scope), `remote-caller`, `restrictions-caller` and `stop-refused`. Every end of one session this host
checks (a single `fleet end` or each target of a batch) that does not end is logged with its code; a refusal of a whole batch, or of a
remote request before it reaches those checks, is not. An open pull request is GitHub's to say and the host
makes no GitHub call, so the caller checks it first: `agent-bridge-quality end-check --repository OWNER/REPO
--folder PATH` reads the folder's branch and its upstream name, asks GitHub in one GraphQL read for open pull
requests headed by either name from any fork, and exits 0 only when there are none (a detached HEAD owns no branch).
An open one, or git or GitHub that cannot answer, exits 1, and the caller does not send `fleet.end`.
`OWNER/REPO` must be the pull request's base repository, not a contributor's fork, and `PATH` must be
the target session's associated checkout. This helper checks only its current and upstream branch names,
not other local branches or all work owned by a session. Callers must establish that association and
account for any other owned branches before treating this preflight as the issue's complete open-PR safeguard.

What the check does not count, by design: files git is told to hide are the repository's own decision about what
is work, so `.git/info/exclude`, `core.excludesFile` and `.gitignore` matches, and files marked `assume-unchanged` or
`skip-worktree`, are not pending. Submodule changes are counted whatever `diff.ignoreSubmodules` says. The git child
runs with no inherited `GIT_*` variable (a `GIT_DIR`, `GIT_WORK_TREE` or `GIT_INDEX_FILE` of the host's own would aim it
at another repository), is pointed at the session's folder with `-C`, and its machine-readable output is NUL-separated.

Resume (#4318, [agent-resume.md](design/agent-resume.md)): `fleet.resume {version:1, request, session}` on the agent's pipe
resumes a fleet worker in place for a coordinator, the same pipe guard as `fleet.end`. The caller's own recorded launch role
must be listed in `agents.resume.roles` (the person sets it; empty = off); the session must be one the launch record shows
a fleet launch, ended, and not the caller's own; it restarts with the settings the host recorded for it (none recorded
refuses; a setting the machine no longer offers falls back to its default). It can still be wider than the original: the
recorded settings hold no launch `role`, so a direct Copilot worker's `launch.workerMcp` narrowing is not applied again; the
machine's current `extraArgs` are passed (an `--add-dir` gets through, which a fleet-route launch does not allow); and the
agent worktree check is not repeated. The host holds the recorded settings while the session lives, for 60 seconds
after it ends, and while a restore is owed. After a host restart, settings reloaded from the last restore file can stay
until the next restart or the bound of 256 launches not yet seen, if the new run never sees the session running again;
once it is seen running and then gone, the usual 60-second drop applies. The launch record keeps one fleet record per session: the resume's
replaces the old when its process is bound. Refusals use `scope`, `policy`, `kill-switch`, `bad-argument`, `running`,
`busy`; the handler writes an audit row for each request it evaluates (none for a remembered repeat; if the row cannot be written a
refusal is still answered, and one made before the launcher is then recorded nowhere). Only the caller needs a recorded role. The other conditions on the session resumed are in
[agent-resume.md](design/agent-resume.md). A person's ticked new supported launch can now receive the required
`read+reply+launch` scope at depth 0, but default-empty `agents.resume.roles` keeps resume off and on HOLD until trusted
own-lane enforcement exists. No enabling step is supplied.

## Listing sessions to resume without asking Agency (#1527, #7526)

`launch.options`, a resume, a restore and a hand-over never ask Agency for its session list. Its
`hub list-local-sessions --json` rebuilt Agency's whole catalog on every ask (18.5 s cold against a
20 s cap, and past the cap with thousands of old session folders, #7471) and held no session
Copilot's own store lacks. With Agency installed, Copilot's store's sessions are listed under Agency,
ranked by transcript activity (the `events.jsonl` last-write time), leaving out any with an empty or
missing transcript, as Agency's list did; with Copilot alone they are listed under Copilot, as before.
`resumablePending` is no longer sent, and the host holds no code that asks for the list (#6719).
Agency is still asked for profiles, on a separate turn (#4711);
this does not bound that lookup or the resume folder checks. A person's explicit session id, like a
resume the host runs itself (a restore, `fleet.resume`, the deaf-session resume), is looked up beyond
the newest 200 and with `launch.resumeCount` 0, and a Copilot session is resumed under Agency when it
is installed. A hand-over still requires its session on the list. Sessions seen running, or started
here and still starting, are left out. A launch that resumes nothing builds no resume list at all (no
transcript reads, no resume folder checks). Each `launch.options` call logs one line of phase times
(launcher lookup, profiles, resumable): counts and milliseconds only. No launcher script or host
setting is changed.

## Agent launch readback and cap tuning (#2173, staged C1)

The local pipe refuses `session.launch` from an untraceable caller (`CallerKind.Other`)
with `untraceableCaller` and a bounded refusal audit under `unknown:local`; it never
treats caller-supplied identity as a person. At the machine, a person can run
`agent-bridge-host agents revoke <session> [--profile <name>]` to invalidate that
session's credential, including launch scope and readback, immediately. The command
is refused inside an agent session; an already-running child is not stopped.

An authenticated local agent repeats the same `session.launch` request, including its
original settings, to read its own remembered outcome. This only reads: a new request,
changed content or another principal's request still meets the existing refusal path.
No new launch operation or agent launch authority is enabled here. Outcomes remain
in memory for 25 minutes after settling. The launch caps are under "Tuning the limits".
Readback removes working-directory, resume, transfer, profile and trust-question data.
A reason outside the fixed safe list becomes a generic sentence; host paths stay private.
A busy startup question is never answered, and its details are not disclosed.

An agent's `launch.options` exposes only installed agents from `agents.inbound.local.launch`
and isolated, approved workspace labels in that grant. It retains offered models,
efforts and contexts, but no paths, resumable sessions, profiles or trust questions.
The read scope is sufficient; missing or revoked credentials cannot read these choices.

## Fleet launch caps (#2770)

The fleet route is a script credential with the `launch:fleet` grant, in a ticked, isolated workspace. **The F7 dispatcher starts its workers through this route**, so
these caps are the dispatcher's: it stays at **6 workers running and 8 launches an hour until the owner raises them**. Three settings, all in the host's config, for the
person at the machine to set (never read from a wire request; who else can change the files is under "Tuning the limits"):

- `agents.fleetLaunch.enabled`: the route itself, **off by default**. Off, every fleet launch is refused whatever else is right.
- `agents.limits.fleetPerHour` (default 8) and `agents.limits.liveFleetWorkers` (default 6): the owner can raise them to a hard ceiling of **60** each. A larger
  number is read as 60 (not an error, so it never turns the route off), and zero, a negative or anything that is not a whole number is read as the default: never unlimited.

Admission is atomic and survives a restart: the hourly count and the live count are taken from the host's durable launch record inside its own lock, and a new fleet
launch reserves its slot in the same step, so two launches at once cannot both take the last one. A fleet launch refused for a cap says which cap and its number in the
refusal reason it returns to the caller. A reservation is never held forever: when the worker exits before its session registers, the launch fails and the slot is released at once; a reservation
whose host crashed before the worker registered stops counting after 40 minutes (the longest follow window, a folder-trust question, is 30 minutes, plus 10), so a
run of failed workers cannot starve the dispatcher. The unregistered record itself stays, so a process that is somehow still running is never adopted.
Agent-started sessions and coordinators have their own caps above and are not counted here, so a full fleet never blocks a coordinator.

## Tuning the limits (#2768)

All of these live under `agents.limits` in `config.json` in the profile folder. To change one, a person at the machine edits that file. The launch limits are read
afresh for each check, so a change applies at the next launch with no restart.

**Who can change them.** The host's commands and pipe do not let an agent session change them: the command line refuses every config change from inside one (exit 4,
#67), `config set` has no key for them, and no pipe or relay request writes them. That is **a safety rail, not a security boundary**
([agent principals](design/agent-principals.md), 1.3): `config.json` and `limit-raise.json` (below) are ordinary files of the same user. Any process of that user that
can write files, an agent session included (a fleet worker can run with Allow all), can edit `agents.limits` directly, or delete or edit `limit-raise.json` and so give
a lapsed raise a new 4 hours.

| Limit | Default | Bounds | What to watch |
|---|---|---|---|
| `launchesPerOriginPerHour`, `launchesPerMachinePerHour` | 3, 10 | 1 to 60 each | `rate-limited` refusals and their retry delay in the launch audit |
| `launchAttemptsPerOriginPerHour` | 20 | 1 to 120 | the same `rate-limited` refusals: every distinct request spends an attempt |
| `liveAgentLaunched` | 6 | 1 to 60 | `live-limit` refusals |
| `agentLaunchedIdleHours` | 2 | 1 to 24 | nothing yet: the idle end is not wired, so no session is ended for idling |
| `fleetPerHour`, `liveFleetWorkers` | 8, 6 | 1 to 60 (the owner can raise them) | the cap refusal ("fleet launch limit: ... limits in force: ...") and its `fleet.launch.cap` audit row; how many workers run |

The same key also holds the message limits (`maxDepth` 3, `conversationMessages` 20, `conversationMinutes` 60, `perPairPerMinute` 6, `perTargetPerMinute` 12; each can only
be lowered, see [host-config.md](host-config.md)). `capRebuilding`, in [the launch design](design/agent-launch-scope.md), is not reported by this host yet.

**A temporary raise of the fleet caps.** To lift `fleetPerHour` and `liveFleetWorkers` for a while, write `agents.limits.raise` with the values wanted
(for example `{ "fleetPerHour": 20, "liveFleetWorkers": 12 }`). The raise lasts **4 hours from the moment the serving host first reads that block**, then lapses by itself
and the base limits apply again. The host reads it when it starts, once a minute while it runs, and at each fleet launch it checks, whether or not the route is on. A
block written while the host is stopped therefore starts its 4 hours at the next start, and one in a `config.json` that does not parse, or in an `agents` section the
host rejects as a whole, has not started. The expiry is the host's own stamp (`limit-raise.json` in the profile folder), not a value in the config, so a restart keeps
the same expiry and reading it again never extends it. A different value starts a new 4 hours, and so does changing back to an earlier one once the host has read the
other; removing the block and writing the same values again does not. A raise above 60 is 60, and a raise below the base limit never lowers it. Starting and lapsing
are each an audit row (`fleet.limit.raise`, best effort; the lapse is written at the first read after the expiry, if the block is still there), and a cap refusal while
it lasts names it ("limits in force: 20 an hour, 12 live; temporary raise until 14:00 UTC"). Once the host has recorded the lapse, setting the clock back does not bring
the raise back; setting it back before then can make the raise last longer. If the stamp cannot be read or written, the raise is ignored; a damaged `limit-raise.json`
is left for the person to delete. The agent-launch limits above have no temporary raise block.

The defaults remain 3 launches per agent, 10 per machine and 20 attempts per agent.
A person can configure higher values within the table's finite ceilings; invalid values
refuse agent launch, never clamp or become unlimited. Raise the attempt budget too when
more than 20 launches per origin per hour are intended. Existing grants keep their own
person-approved caps: raising host policy never widens them. These are authorization bounds,
not launch targets or a new automatic machine-health admission gate. The gate reads changes
on its next check and records `rate-limited` refusals with the retry delay and caps in
force. Watch refusal counts and retry delays in the launch audit before and after a
change. Refusal audit records share the pipe's per-principal windowing: 60 per hour,
then counted summaries at most once a minute. These caps, the live limit included, apply to agent grant launches only; the
gate's counts reset on restart, while each grant's own counts are kept on disk ([host-config.md](host-config.md),
`agents.limits.*`). Idle ending is not enforced. The owner's temporary raise covers the fleet caps only (above).

## Dispatch facts seam (#2788, not wired)

`LaunchService.CaptureDispatch` lets a trusted dispatcher take a read-only copy of
the resolved launcher's configured extra arguments at dispatch time, together with
the explicitly authenticated principal. Later configuration changes cannot alter
an existing snapshot. Missing or unauthenticated identity is passed as null; empty
or whitespace identity is also reported as null, never inferred from request fields
or a peer label. Capturing these facts performs no launch, gate check or audit write.
No existing launch path calls this seam yet; LocalApi and CheckLaunch wiring is #2774.

## What agent-ha-bridge does

From `hooks/daemon-launch.ps1` (`Use-DaemonLaunchRequest`, `Resolve-DaemonRequestedLaunch`,
`Start-DaemonLaunch`, `Update-DaemonPendingLaunch`) and `hooks/session-launch.ps1`
(`Start-BridgeCopilotSession`, `Get-BridgeNewSessionArguments`, `New-BridgeSessionWorktree`,
`Get-BridgeResumableSessions`):

* **Where.** Only a workspace in `newSession.workspaces`, labelled; discovery suggests folders
  but never approves one. A resume only in its own folder, and only if that folder is an
  approved workspace itself, not one below it (or is in a worktree this host or agent-ha-bridge made for an
  isolated one; agent-ha-bridge's are resumed in but never counted, locked or removed). Paths are compared
  physically, links resolved.
* **How.** `Start-Process` of the agent's executable (CreateProcess with a new console), in
  the working directory, with the daemon's environment plus the agent token variable. The
  daemon runs unelevated in the user's logon session (a logon task, hidden through a `.vbs`),
  so the agent's console is a normal window on the person's desktop. No window title is set
  on Windows.
* **Width (historical, before dedicated conhost above).** The host's launches (Windows) opened the agent's console in a normal window, shown
  as any program started from the desktop is. When Windows Terminal is the
  default terminal it takes the console over (tabs, scrollbars, a live title), and the person
  can type into it at the machine; otherwise the console host shows it. The width is whatever
  that window gives. #1160 made the host start every launch minimized and widen its console to
  250 columns, so a long Copilot form's tab bar would show every title; the console host then
  kept the console, and the session opened as a bare console window instead of in Windows
  Terminal, without tabs, with a cut-off footer and a stale title, and the owner could not type
  into it. That promise of 250 columns is given up. Where a form's tab bar (the console's width
  less four) is too wide for the window, Copilot draws a windowed bar and the host checks
  the labels it shows, answering the form field by field (host-answers.md, #1554).
  Copilot launches (including Agency) now request a modest minimum of 100 columns and
  30 visible rows through the injector's `--launch-size` mode. It grows the buffer before
  growing the visible window, preserves larger dimensions, and verifies both afterwards.
  One attempt runs immediately after launch and one when the host first reads the screen;
  neither retries, including on failure. Both bind the PID to its exact creation time.
  This may visibly enlarge a narrow window, but does not minimize it or change terminal
  settings. A terminal or display that refuses the resize is logged; later manual resizes
  are not overridden. Screen reads still use the full buffer width, and reply checks still
  refuse a narrow working box or an unknown, shell or vim-normal mode
  ([related issue](https://github.com/danswett/agent-bridge/issues/1013)).
  The buffer-only `--widen` (host-answers.md) remains unchanged and no launch calls it.
* **The command line**, per agent: Copilot `--session-id <id> --banner [--model]
  [--reasoning-effort] [--context] [--allow-all] [extras] [-i <prompt>]`; Agency `copilot
  [--profile-only <profile>]` then Copilot's; Claude `--session-id <id>` (`--resume <id>`)
  `[--model] [--effort] [--autocompact] [--dangerously-skip-permissions] [extras] [-- <prompt>]`;
  Codex `--no-daemon -c model_reasoning_summary=detailed [-c model_reasoning_effort=…]
  [-c model_context_window=…] [resume] [--model] [--ask-for-approval never] [extras] [<id>]
  [-- <prompt>]`. Line breaks in the prompt become spaces.
* **Binding.** Copilot, Agency and Claude are given a fresh session id; Codex picks its own,
  and its launch is bound to the first registration written after it. A launch has started
  once its session registers; one process at a time is followed, for up to 10 minutes.
* **Trust.** Claude can stop on "Do you trust this folder?" (and, with Allow all, its Bypass
  Permissions warning) before it registers. The daemon reads the window, asks for a second
  press of Launch within two minutes, and then answers it. While it waits, a launch an agent
  requests is `busy`. Codex's "Hooks need review" is reported, never answered.
* **Isolation.** A workspace marked `isolate` starts each new session in
  `~/repos/wt/<repo>-<yyyyMMdd-HHmmss>`, `git worktree add --detach` at a freshly fetched base,
  marked `agent-bridge-created` in its git administration folder, locked while the session
  starts, capped per repository (10), failing closed. The cap is enforced after a reclaimer
  has removed finished, idle, marked worktrees.
* **A folder of repositories.** A new Copilot or Agency session (not a resume or transfer) in
  a workspace that is not itself a git checkout but holds one directly below it (`~/repos`)
  starts in its empty `.agent-bridge-workspace` folder, made if missing. Copilot lists every
  `AGENTS.md` and `CLAUDE.md` below where it starts, and on 2026-12-10 about 2,200 of them
  failed every turn for want of context. Copilot trusts the folder as it trusts the workspace;
  a session that ran there resumes there and counts as the workspace's. A link in its place is
  not used: the session starts in the workspace, and the log says so.

## What this host does

The same, from a request that carries every setting and the whole prompt, with these
differences, each deliberate:

| | agent-ha-bridge | This host |
|---|---|---|
| The request | A press of a shared button, with a payload slot for settings and the long prompt | One `session.launch`, with a request UUID: a resend gets the first outcome and starts nothing |
| The prompt | Any length through the payload; line breaks become spaces | At most 16 KiB in the request; every control character becomes a space; one starting with `/` or `!` is refused (the agent would run it as a command, as for a reply); one too long for the command line is refused, not cut |
| A batch-file agent (npm's `copilot.cmd`, `codex.cmd`) | Quoted for `CommandLineToArgvW` only, so `cmd.exe` acts on `&`, `|`, `%VAR%` in the prompt | `cmd.exe /e:ON /v:OFF /d /c` with each argument quoted as Rust's standard library does since CVE-2024-24576: `%` cannot expand and nothing can leave its quotes. Tested end to end through `cmd.exe` |
| Folder trust | Answered by the bridge on a person's second press | **Never answered on its own.** The outcome says the agent is asking, with the question (folder, repository root, the agent's words), and a person answers it at the machine or, with `launch.remoteFolderTrust` on, from their phone, browser or Windows app with a command that device signs (`launch.trust.answer`, below). Never on a press of Launch, from Home Assistant, the MCP server or an agent. Copilot's own "Confirm folder trust" is recognised too. Launches are `busy` while it shows, for up to two minutes |
| Worker MCP servers | Copilot loads every server in the owner's `mcp-config.json` into every session it starts | A direct `copilot` launch that carries a `role` has every owner server not listed for that role in `launch.workerMcp` disabled by name, and the built-in servers off unless listed. The coordinator MCP tool now supplies `default` when the role is omitted: Copilot workers keep none unless `launch.workerMcp.default` lists them, except the `slipgates` messaging server, which every worker keeps. Coordinators that relied on full MCP must request an explicit listed role. Null or blank roles are refused by the tool; caller-supplied origin fields are ignored. Person-started launches without a role stay unchanged. This is a cost/context control, not a security boundary or new launch authority: the host still narrows only on a role, direct Copilot only; Claude and Codex are not narrowed, and Agency still uses `--profile-only` when a profile is set. The local pipe's agent-launch refusal is unchanged. A restore does not carry the role yet, so a restored worker starts with the owner's list ([host-config.md](host-config.md)) |
| Copilot account | The session uses whichever login Copilot has stored | A Copilot or Agency launch passes the user-level `COPILOT_GITHUB_TOKEN` to the child and first checks the account with the host's own calls, before a worktree or process exists. On the Copilot CLI's own sign-in (`launch.copilotAuth`) it checks and hands over the token that sign-in stored for its github.com `lastLoggedInUser` instead. No credential, a bad one, a different login than `launch.copilotAccount`, or an identity check that cannot finish is refused with a plain reason that names what is missing; a token that fails is never swapped for the sign-in. Quota never refuses: none left or unreadable is logged and the launch goes ahead. The Agency profile never picks the account ([host-config.md](host-config.md)) `launch.agents.copilot.account` (and `launch.agents.agency.account`, since Agency wraps the Copilot CLI) can choose the stored login instead (no check; every token override cleared in the child) or a named token from `launch.tokens`, read from the credential store at launch and checked the same way |
| Followed | One launch at a time; a newer press stops following the last | Each launch is followed on its own; starting (worktree, process) is one at a time |
| Codex binding | The first Codex registration written after the launch | A new Codex session whose process is the one started or runs under it (a process-tree walk, start times checked so a recycled id does not count). Timing alone only when the process cannot be traced and no other Codex launch could claim the session; a session is bound to one launch at most |
| Resuming twice | Prevented by following one launch at a time | A session a launch started an agent on is not resumable while that agent runs, checked again under the start lock, so two presses from two devices start one agent |
| Agency as a batch file | Run through PowerShell | `agency.cmd` is asked for its profiles through `cmd.exe` with the same quoting as a launch |
| The answer | Intermediate notes, then `started`, `failed` or `unconfirmed` | One result, after up to 60 s: `started` with the session id, else `unconfirmed` (still followed for 10 minutes, to release its worktree lock once it registers), `failed`, `busy` or `refused` |
| Models | Discovered by starting each agent headless (Copilot's JSON-RPC, Claude's SDK, Codex's app-server) | Not discovered: the configured list, else built-in plus live-session models; the configured default is also offered. The [account-scoped discovery design](design/launch-model-discovery.md) specifies event-driven asks, labeled fallback and missing capture evidence; it does not enable probes. An effort a model does not take is not moved to one it does |
| `auto` | The installed agent used most recently, then signed in | The first installed, in order (Agency, Copilot, Claude, Codex) |
| Codex without a prompt | Opened, then a first message offered from the card | Refused: Codex creates its session only on a first message, so a launch must carry one |
| Codex with no hook setup record on this profile (CHANGE, owner-approved Nov 22, #3644) | Started; the legacy hooks reported it | Refused `codexHooksMissing`: a migrated profile never had a Codex registration (#3648), so a launched session could not report. The reason says to run Set up for Codex on this machine, then approve Codex's hook trust prompt once. The record is read from the host's cached readiness scan (`agent-bridge-owner.json` in the Codex home, absent), never from the Codex home at launch. An unknown or incomplete record, and the trust prompt itself (unreadable), refuse nothing; Claude and Copilot are not asked |
| Attachments | No | Copilot and Agency: files sent first (as for a reply) are staged privately and the prompt mentions each as `@path` |
| The agent token variable | Set in the child's environment, so a launched agent drives the bridge as itself | No agent principal yet (#45). The agent gets the host's environment plus `AGENT_BRIDGE_SESSION` (its session id, or `launched` for Codex), which everything it runs inherits, however detached; the host's own command line refuses to change its config or sign in when it is set ([local-pipe.md](protocol/local-pipe.md#who-may-manage-the-host)) |
| Where the host runs | A logon task, always on the desktop | Wherever it was started. Launching is offered only when the host is unelevated, interactive, in a logon session with a desktop (`WinSta0`); elevated, as a service or over SSH it is not, since the agent would be an administrator's, or on no screen |
| Worktree marker | `agent-bridge-created` | `agent-bridge-host-created`, so neither product counts or claims the other's trees. Mutex `Local\AgentBridgeHostWorktree_<sha256>`, lock reason `agent-bridge-host-launch:<hex>` |
| Reclaiming worktrees | Before each isolated launch, by its rules | The same rules, at the same point ([below](#reclaiming-finished-worktrees)), for this host's own marker only, and the same two exempt build outputs. Each tree kept is logged with its reason |
| Incomplete discovery | Every launch refused while it lasts (`Launch held: waiting on …`) | Only what reads an absence waits: a resume of a held agent's session, or of one not on the list, and a new Codex session are `busy`, saying what holds it; nothing is reclaimed. Other new sessions start ([v1-launch.md](protocol/v1-launch.md#while-discovery-is-held)) |
| macOS and Linux | tmux | Not offered yet |

## Session discovery cadence (#2296)

File watchers wake the source immediately, with a 50 ms debounce for bursts. A quiet
source with no sessions or discovery hold reconciles every 15 seconds, including when
watchers are unavailable or drop events. Sessions and holds retain the active poll
interval (one second by default), as do the 30 seconds after a watcher wake or an
observed session process exit. Transcript wakes cannot postpone reconciliation.
These deadlines use monotonic time, not the wall clock. Session watchdogs and explicit
launch-time refreshes keep their existing behavior; shutdown cancels every wait.

## In order, for every launch

1. Request UUID (`refused` otherwise). Every outcome is remembered for 15 minutes and
   returned for a repeat, which starts nothing.
2. Platform, agent-ha-bridge (G5), `launch.enabled`, and whether this process can start an
   agent on the desktop (`refused`); `LaunchProtocol.Check` (`refused`).
3. A trust question waiting (`busy`; an agent's launch waits its start turn instead, up to
   `launch.queue.waitSeconds`). A resume not on the list while discovery is held
   (`busy`).
4. The machine's options, resolved for this launch, and the request against them: the
   launcher installed; a resume on the resume list (built only for a resume, above), or a person's
   explicit id or host-run resume found by id past `launch.resumeCount`, its
   launcher of its kind, its folder still approved; otherwise an approved workspace, existing;
   profile, model, effort and context among those offered, the machine's default for each left
   out; permissions (`refused`, naming what is offered).
   An unoffered agent, model or workspace names this host's display name, the one refused
   cause and the offered list used here: `model not offered by <machine>: '<model>' for
   <agent>; it offers <choices>`. The displayed list is capped at 512 UTF-8 bytes, with a
   notice pointing to `launch.options` for the full list when shortened; the options themselves
   are unchanged. Rejected workspace values are not echoed because they can be paths.
   No process starts and no other machine is tried.
5. Attachments, claimed for this launch (`refused` if the agent cannot take them or they are
   not held for this device).
6. The start turn, one launch at a time. agent-ha-bridge and trust again; a resume, or a new
   Codex session, whose agent's discovery is held (`busy`). An isolated
   workspace gets its worktree (below), a resume in one of this host's worktrees reuses it;
   either is locked until the session registers. Attachments are staged. The command line is
   built and checked for length (`refused`). The agent is started (`failed` if Windows will
   not): a dedicated conhost with visibility from `launch.hiddenConsole` (hidden by default;
   see [Terminal process isolation](#terminal-process-isolation)), the workspace as working directory, the host's environment.
7. The launch is followed: every 500 ms, a discovery pass (during the first 60 s) and a look
   for its session; its window read every second for a startup question; its process checked.
   Registered: `started`, except for Copilot, which registers (its `inuse.<pid>.lock`) before
   its window is ready and can ask its trust question after that. Its launch is `started` only
   once its window shows its input box or key footer, and `unconfirmed` if neither shows within
   20 s. It is still followed after that, so a trust question it draws later still makes other
   launches `busy`. A launcher that exits, handing the session on, is followed through the
   session's own window. Exited first (with 3 s for a launcher that hands over and exits):
   `failed`. A trust question: `unconfirmed`, and other launches are `busy` while it shows, up
   to two minutes. Codex's hook review: `unconfirmed`. Nothing in 60 s: `unconfirmed`. It is
   followed for up to 10 minutes in all (30 while a trust question a person may answer from
   their devices waits); its worktree lock is lifted once it registers, and left for a person
   to look at if it never does. If following stops while the last window read showed a startup
   question, the process still runs and no session has registered, the launch stays listed for a
   person ([left waiting](protocol/v1-launch.md#left-waiting-at-a-question)).
8. A trust question answered from a person's device (`launch.trust.answer`, with
   `launch.remoteFolderTrust` on): the host checks the signed command and that its signer is a
   person's device on the relay that was approved at the machine (`launch.remoteFolderTrustDevices`), reads the agent's window again, and types only into that
   agent's own console while the folder and options read exactly as they did. Trust moves the
   highlight to the trusting option (Claude highlights "No, exit" first), sees it there, and
   presses Enter; Quit presses Esc. It answers `started` once the session registers (Copilot:
   its window ready), `declined` once the agent closes, and otherwise `unconfirmed`, "Not
   confirmed: answer at the machine", after 60 s. Nothing is typed twice.

### The PWA keeps the last choices

`launch.options` puts the agents, profiles and resumable sessions together on each call (Agency's
profiles kept for up to 10 minutes, sessions from each agent's own store, above), which can
be slow on a loaded machine (its 60 s budget bounds only the resume folder checks). The PWA
therefore keeps the last answer from each machine (memory only) and shows it at once, with its age,
while it asks again in the background (#1527). The kept copy is only for display: the host checks a
launch's agent, workspace and settings against what it offers then, so a stale choice of those is
refused there, never launched. A person's resume is found in the host's resume list or looked up by
id in the local store, still checked for an approved folder and a non-live session.

## Isolation

For a workspace with `isolate: true`, each new session (never a resume):

1. `git rev-parse --show-toplevel` in the workspace: its repository (fails closed outside one).
   The workspace's subfolder in the repository is kept, so a workspace at `repo\src\svc`
   launches in `<worktree>\src\svc`.
2. A per-repository mutex across processes, by the repository's common git folder; a second
   operation at once is refused, not queued.
3. Finished worktrees are reclaimed ([below](#reclaiming-finished-worktrees)).
4. `git fetch origin --quiet` (a failure is logged and the local base used); the base is
   origin's default branch, else `origin/main`, `origin/master`, else `HEAD`.
5. The cap, counted after reclaiming: worktrees registered with the repository that carry
   this host's marker, against `launch.worktrees.limit` (0 is no cap). At the cap: `refused`.
6. `<root>\<repo>-<yyyyMMdd-HHmmss>` (local time), `-1`, `-2`… for a name in use, then `git
   worktree add --detach <target> <base>`, and the marker written into the worktree's git
   administration folder with the time.
7. `git worktree lock --reason agent-bridge-host-launch:<random>`, lifted only if the lock
   still has that reason once the session registers.

Worktrees are under `launch.worktrees.root`, by default `~/repos/wt`, the same root
agent-ha-bridge uses: shared with other sessions and other repositories. This host never
sweeps it, and never touches a worktree it did not create.

### Agent-created worktree check (#2285, #1447 W2)

For a host-supplied `agent:` principal, the launcher checks only the result of this
launch's `Worktrees.Create`, immediately after creation and before reservation, credentials
or process start. Existing trees, resumes and transfers cannot take this path. W1's check
requires isolation, host provenance, the approved repository/subdirectory, detached HEAD
and clean state, and refuses links and the agent's project configuration. Claude's and
Codex's lists are confirmed ([agent-launch-scope.md §3](design/agent-launch-scope.md#3-what-an-agent-launch-may-contain),
which also says what the check cannot guarantee for Codex); other agents fail closed. A
missing or thrown check also refuses. A Codex launch that passes is still refused, on every
`agent:` route (a grant's and `fleet.launch` included), unless a worker credential was issued
for it; none is yet.

A refusal removes only the new tree, using an in-memory creation receipt bound to this
request and the immutable creation commit, using protected, nonrecursive removal.
Before adding it, the host binds the unused target to its physical parent and snapshots the
repository's worktree administration. Before writing a marker or issuing a receipt, it requires
that exact nonlinked target and a new administration folder pointing back to it. A relocated
or substituted root is refused and retained without cleanup, never marked or adopted as owned.
A pre-existing or copied result
cannot authorize deletion. New commits (including checkout-hook commits), changed, linked,
ignored or otherwise unsafe data are retained with a readable cleanup reason, never
force-deleted. The refusal writes one agent audit
record; an unavailable audit is reported explicitly. Repeating the request returns its
remembered result without another tree or audit, and a removed tree spends no worktree slot.
The start turn is released on refusal. Person launches and folder-trust handling are
unchanged; user-profile agent settings still apply.

## Reclaiming finished worktrees

agent-ha-bridge's `Remove-BridgeFinishedWorktree`, protection for protection. It runs where
agent-ha-bridge runs it, before each isolated launch (not a resume) and before the cap is
counted, with the repository's worktree mutex held. agent-ha-bridge does not run it on a
timer, so neither does this host. It is best effort: anything it cannot clear stays, and the
launch goes on to the cap.

**Which worktrees.** Only those the repository's own `git worktree list --porcelain` registers,
never anything found by looking in the shared root, so a worktree of another repository is
never even considered. Of those, only the ones carrying this host's marker
(`agent-bridge-host-created` in the worktree's git administration folder): not
agent-ha-bridge's, not one a person made, and not one made before the marker existed. Never
the primary checkout.

**What keeps one.** Unknown means kept. A worktree stays if any of these holds:

| | Logged as |
|---|---|
| Whether a session is using it cannot be established (below), which keeps every one | `N worktree(s) were retained: whether a session is using them cannot be established (…)` |
| A live session, of any agent, works in it or below it (physically, links resolved) | `a live session is working in it` |
| A session waiting to be restored after a reboot or a crash worked in it or below it, or the host's record of those cannot be read, which keeps every one ([below](#restoring-after-a-reboot-or-a-crash)) | `a live session is working in it`, or `the sessions waiting to be restored cannot be read` |
| Its git common folder is not the repository's | `which repository it belongs to is uncertain` |
| It is locked (`git worktree lock`): a launch still starting, or anyone's lock. A launch lock this host process is not starting and that is over 40 minutes old was left by a host restarted mid-launch (#7790): it is unlocked and the rows below decide | `it is locked (…)` |
| A tracked entry is a link, a submodule or a conflict; a path in it is a junction or symlink; a tracked file is missing | `it holds a link, a submodule, a conflict, or a tracked file that is missing or unreadable` |
| Any uncommitted or untracked file | `it has uncommitted or untracked files` |
| Any ignored file except the build outputs named below | `it has ignored files, which may be someone's local data` |
| A branch is checked out | `a branch is checked out in it` |
| `HEAD` has a commit that is not in the base (resolved to a commit in the repository, so with no `origin` it is the checkout's `HEAD`; agent-ha-bridge reads `HEAD` inside the worktree there, which finds nothing ahead) | `it has commits that are not in the base` |
| Its marker's time is missing or unreadable | `its ownership marker has no readable time` |
| Made less than `launch.worktrees.idleHours` ago | `it is younger than launch.worktrees.idleHours` |
| Git cannot answer any of these | `its git state cannot be read` |
| Git is working in it (its `HEAD.lock` or `index.lock` exists) | `git is working in it` |
| Removal stopped partway, because something arrived in it meanwhile | `its removal stopped without deleting anything recursively (…); the tracked files it had removed were restored` |

Each is logged once per launch as `retained worktree <folder name>: <reason>`, and a removal
as `removed finished worktree <folder name>`: the folder's name, never a path or a file in it.

**Live sessions.** Nothing is reclaimed while session discovery is held
([v1-sessions.md](protocol/v1-sessions.md#discovery-held)): a session it could not see may be
working in any of the trees, so the snapshot is unknown (`session discovery is held, waiting
on …`), asked again before each removal so a hold that begins meanwhile stops it. Then a
strict snapshot, agent-ha-bridge's `Get-BridgeWorktreeUsage`, not session discovery: every Copilot, Claude and Codex process (through every way this host recognises
one) must be accounted for by a session with a readable working directory (Copilot's
`workspace.yaml` for the session its `--session-id` or `inuse.<pid>.lock` names; Claude's and
Codex's agent-ha-bridge registrations, whose time must fall within the process's life). It is
unknown if any Agency launcher is running (it cannot be told from a session still starting),
if a process's start time cannot be read, if a registration cannot be read or names a different
live process, if a lock is older than its process, or if a session folder, registration or
working directory is a link or cannot be resolved. Since Agency stays running for as long as
its session does, **no worktree is reclaimed while any Agency session runs on the machine**,
exactly as with agent-ha-bridge.

**How it is removed.** Never `--force`, and never `git worktree remove`, which deletes ignored
files recursively even without force. With the worktree's own `HEAD.lock` and `index.lock`
taken (so nothing else works in it meanwhile), every check above is made again, liveness
included; then the clean tracked files are deleted through a private index (`git read-tree
HEAD`, `git rm -r`, which refuses a modified file), the named build outputs by exact path,
each folder with a non-recursive delete, the `.git` pointer moved aside and the worktree
folder deleted only if empty. Anything that arrived since makes a delete fail: the pointer is
put back and `git checkout-index --all` restores only the tracked files that are missing,
never overwriting one. The worktree's administration folder is left for git's own maintenance
(`git worktree prune` across the repository would also retire other owners' missing trees).

**Build outputs.** agent-ha-bridge exempts exactly `hook/agent-bridge-hook` and
`hook/agent-bridge-hook.exe`, the native hook its `AGENTS.md` tells every session to build,
without which every worktree of that repository was kept for ever and the cap refused all
launches there (#143). This host exempts the same two files, so a worktree of that repository
is reclaimed the same way under either product. They are exact paths, not patterns or folders,
and are reproducible only because a worktree reaches removal with no tracked file modified.
agent-bridge names none of its own: its build output is `bin/` and `obj/` folders, and an
ignored folder keeps a worktree like any other ignored data, since removing it would mean a
recursive delete. A worktree where agent-bridge was built stays until a person removes it.

## Restoring after a reboot or a crash

A machine that reboots, or a host that crashes, takes the sessions running there with it (#780).
The host keeps a record of the sessions it sees live, and when it starts again it restores those
that died, idle, through this page's resume path and every rule it has, and says what went.

**The record.** `restore.json` in the profile's folder, beside `config.json`. For each live session
only what `launch.options` already says of one: its id, agent, title, folder, model, whether a turn
was running and whether a question was waiting, and for a session this host launched, what it was
launched with (launcher, workspace, worktree, profile, model, effort, context, permissions), and
when this host restored it, until it has stayed live 10 minutes (for a session restored on request that the record holds no entry of, in `stamps`: its id and when, kept a day at most if it never registers). Never a prompt, a response, a
question's words or an attachment. With it, when the machine booted, the logon session's number
(an opaque id, so a missing logon marker within the same logon is not read as a new logon), this run's
`machine.instance`, when it was written and, after a clean stop, `stopped`. It is written on each
change that matters, at most every 250 ms, whole: to a temporary file, flushed to the disk, then
renamed over the last, so a power cut leaves the record before or the record after. A session that
goes stays in it for 60 s more, because a shutting-down machine ends its agents before its host. A
record that cannot be read (or one from a newer host) is set aside as `restore.json.unreadable`,
offers nothing, and keeps every worktree, on that start and every later one, until a person
removes that file: what was owed is unknown, and unknown is never read as nothing owed. So is one holding a field longer than the host ever writes, by the protocol's own limits: an id or a launch setting past 256 bytes, a title past 240, a model past 256, or a folder past Windows' longest path (32,767 characters); the host cuts the title and model it writes to the same limits. And one whose owed entry lacks its `entry`, `cause`, `at` or `decided`. One that
cannot be moved aside is left as it is and never written over: the record does not start that run.

**At start**, after discovery's first pass, each session the last run saw live is judged:

| | |
|---|---|
| Running now | Adopted as it is. Nothing to restore |
| Its agent's discovery is held ([v1-sessions.md](protocol/v1-sessions.md#discovery-held)) | Waits, and is judged once it can be: never read as gone (§6.3, #43) |
| The machine booted since (boot times more than 2 minutes apart), or on Windows the person's logon is new (a sign-out, or a shutdown with Fast Startup, which keeps the boot time): an empty, volatile key of the profile's, `HKCU\Software\AgentBridge\logon-<hash>`, which Windows drops with the logon and which holds no value (uninstall removes any left behind), missing, and the logon session's number not the one the record was written in; a start makes it only once it has written its record, so one that goes down before that leaves the next start reading the logon as new too | Died: a shutdown or a sign-out ends every session, so an ending written as it went down is the shutdown's |
| Same boot, and the last run saw it go | Ended under the host's eyes |
| Same boot, and its agent's endings are not yet all taken in (on a machine migrated from agent-ha-bridge, a Claude or Codex SessionEnd still in the hook intake's spool) | Waits until the intake has drained the spool, then is judged; while the profile's `intake.json` cannot be read no intake runs, and it waits; so it does while the intake cannot claim the spool (another host has it, or the claim file cannot be opened), since nothing here takes it in |
| Same boot, and its agent recorded a normal end | Ended. Copilot: a `session.shutdown` of the main agent after the last `user.message` and the last `session.resume` in its `events.jsonl`. Claude and Codex: its hook registration says `Ended` (their SessionEnd hook), the newest of its roots; an ending read while discovery was held is kept, since the intake may prune the registration before the hold lifts |
| Same boot, a Claude or Codex session, and its registration is gone | Uncertain: agent-ha-bridge's daemon prunes an ended registration within about a minute, and a Claude one once it is 240 minutes old, so its absence says nothing either way. Not offered, not in the push and never restored; its folder is kept from the worktree reclaimer for as long as an offer's (7 days), and the host log says so |
| Otherwise | Died with the host |

The cause is `reboot` across boots or logons; on the same boot, `restart` if the last run wrote `stopped`, else
`crash`. That legacy wire name means an unexpected stop, not a confirmed crash: an external stop
or the launcher's job closing leaves the same record. Continue says "the host stopping unexpectedly";
an unrecognized in-memory cause uses "an interruption", never a guessed crash.
A Copilot session a person closed while the host was down, with nothing its agent records, reads
as died: it is offered, never typed into. A Claude or Codex one whose registration is gone reads as
uncertain (above): not offered, its folder kept.

**Restoring.** Once every session is judged, or 10 minutes after start while one still is (its agent's discovery held: those
judged are not kept back by it, and it is restored once it is judged, #855), what this start found died is restored, newest first,
one at a time, each as a resume from Launch would be (`launch <id> (host-restore): …` in the log):
every check that resume meets (agent-ha-bridge, `launch.enabled`, discovery held, its folder still
approved, not already running, busy while a folder-trust or Bypass Permissions question waits for a
person) and no prompt, so the session opens **idle** and nothing is typed. The agent's `extraArgs` in `config.json` (on a machine migrated from agent-ha-bridge, its imported `newSession.extraArgs`, which go to every agent's) are checked first (Engineering's ruling on #837; Launch is unchanged). A restore is refused, and the session stays offered, when they hold the agent's prompt flag (`-i` for Copilot and Agency, `--` for Claude and Codex), or any token that is not an option on the agent's allowlist with its value in the expected form: so no positional token, no `--` and nothing after it. The allowlist holds only options confirmed from each agent's own `--help` to carry no prompt: `--add-dir <directory>` for Copilot, Claude and Codex, its value a full path (as the next argument or after `=`). Agency has none yet, so its restores are offered rather than automatic. The refusal, which is logged, names the option and never a value. An extra argument could submit a prompt (`-i`, or Claude's bare positional one) or grant what the recorded permission mode does not (`--allow-all`, `--dangerously-skip-permissions`, `--ask-for-approval never`), and one an agent adds later could do either. Folder trust is never
answered: a restore that meets the question is `unconfirmed`: never counted restored nor shown with `restored` or Continue (one tap would type into the question), with replies to it refused while its window has not been seen ready (`LaunchService.HeldForReply`), and offered until its session registers; seen ready later, while its launch still follows it (even after its stamp is cleared, 10 minutes live), it is counted and shown restored then (`LaunchService.SeenReadyLate`), with the notification sent then if it was all that one waited for, and the next waits while launches are
busy, trying again every 15 s. It is not limited to the resume list's length: the session is found by its id, whatever its age, and a Copilot session with no summary or prompt to name it is found too, as "Copilot session". Its settings are what
this host launched it with, each kept only while `launch.options` still offers it (else the
machine's default), and one that launch left to the agent is left to it; a session started by hand, of which nothing is known, asks permission, whatever
the machine's default is: it is never given Allow all it may not have had. A restore that is refused
or fails stays offered (one that registered and then failed, as one that died again). Restored, and once its window has been seen ready, a session carries `restored` ([v1-sessions.md](protocol/v1-sessions.md#sessions))
for this run, at most 24 hours (the badge goes then; what the interrupted run left stays hidden while the session lives): when, why, whether it went mid-turn or with a question waiting, and
for one that went mid-turn `continue`, the words of the reply a client offers as **Continue**
("You were interrupted by a reboot at 03:12; carry on where you left off", in the machine's time).
Continue is an ordinary `session.reply` a person sends, with no more trust than any reply; no host
sends it, and `midTurn` and `continue` go once a prompt arrives after the restore, whether its turn is still running when the host looks or has already ended. A question or approval the interrupted run left waiting is not shown as asked (`questionLost` says it went); one asked after the restore is. Nor is the turn it was in shown as running: the session reads idle until a prompt arrives after the restore. That boundary outlives the host run: the record keeps each restored session's `boundary` (its latest restore), with `interrupted`, the ids of the questions it set aside as the interrupted run's and still unanswered (a stale Claude hook approval by its tool and time), the newest 64 of them (one left out is shown as new after a restart, never a new one hidden), for as long as it keeps the session, live or owed (one held undecided at a start and adopted once the hold lifts keeps it too), apart from the crash-loop stamp, and a host started again holds it on the sessions before its first discovery pass publishes them, so the interrupted run's question is never listed again as asked, or answerable, after a host restart. Replayed, those questions are told by their ids, not their times: a question asked after the restore that a clock set back dated before it is still shown. An entry without `interrupted` (an older record, or one not yet read with its boundary) is told by time, as before. The badge and Continue are not shown again. Replies still read the transcript first and refuse while it holds an unanswered ask, since typing into a question the agent may still show would answer it; for Copilot, a turn left open by a CLI that was killed ends with the new CLI's `session.resume`, but what it left asking still keeps replies out (the new CLI may show it again without writing it again, and Enter would accept it) until it is completed, aborted, replaced by a question the session itself asks since (a subagent's is its own, #855), or a prompt is typed at the machine; an answer to it is refused as stale.

**Crash loops.** Each restore is stamped in the record **before** its launch (on its owed entry, or in `stamps` for one the record holds no entry of), so a session that registers and dies at once, with the host, is still known as restored. A restore that starts nothing (busy, refused, or withdrawn because the host is stopping or its caller cancelled it before the agent started) puts back what was there before, its own stamp and mark only; a restore that registers and dies before its launch returns is offered as a loop. A restored session that dies before it has been seen live 10 minutes (with the host
watching, judged as at a start, so one its agent ended normally does not count; or found dead at the next start, including an offer an earlier run restored whose session had not registered) is not restored again: it is kept owed, offered, and counted in
`loops`. Its stamp is cleared only once it has been seen live that long; one still waiting to register (at folder trust) keeps it. A host that keeps starting
cannot restore one more than once. A host that stops while a restore waits its turn starts nothing more, and lets the one under way finish (a few seconds at most) before its last write, whether the queue's or one asked for; a stamp carried by no entry that never registers goes after 24 hours, with a write due then.

**What died** and was not restored is kept in the record as owed, offered for 7 days (counted from when it is offered, and let go on time while the host keeps
running; one still being judged is never let go) unless it is resumed or seen live again, and said in `hello`'s `machine.restore` ([v1-sessions.md](protocol/v1-sessions.md#hello)) for
this run, at most 24 hours, and in one `restored` notification, sent when every session is judged and
restored, or 10 minutes after start, and only if this start found any that died. The notification
says how many were restored (a session restored and then offered as a loop is counted once, as a loop) and counts those offered, and names only those, restored or not, that went mid-turn or with a question waiting; the rest are left to Launch, which offers those its resume list holds (the newest `launch.resumeCount`; none at 0); one an earlier start offered is offered still in
`hello`, not notified again, and is not restored by a later start: a person can resume it from Launch while that list holds it.
One an earlier start was still judging is judged now, as of this start's cause. Beside agent-ha-bridge,
or while the machine is read-only or launching is off, nothing is restored: the sessions are only
offered (design G5), and are restored if the machine takes launches again while this run lasts.
A host the logon task's launcher started after the person pressed Stop in the app restores nothing: it
looks for the app's Stop marker before the record starts, and exits as it always has; and no restore
resumes an agent until it has looked again with its pipe open, so a Stop pressed while it starts leaves
what died offered (#986). With
`sessions.restoreOnStart` off ([host-config.md](host-config.md)), nothing is restored, what went is
said and nothing is kept owed, and what earlier starts kept owed is let go. (**Proposed, not built,
#948:** a person may restore what this run said from a client, `restore.run`, for as long as the
notice offers it; [restore-run.md](protocol/restore-run.md#what-changes-in-the-record).) Off only because
`config.json` could not be read, nothing is restored but what died is kept owed, as when it is on.

**For other callers** (#800, sessions an expired sign-in stopped): `ISessionRestorer.RestoreAsync`
resumes one session the same way, through the same one-at-a-time queue and checks, marks it restored,
once its window is seen ready (#855), with the cause it is given and Continue when it went mid-turn, and is refused while the machine is
read-only, or while that session is already running or being restored. It is busy, and starts nothing,
while the restore record cannot take its stamp first: the recorder did not start (a record that could
not be set aside) or failed, or the write failed.

**Worktrees.** The reclaimer keeps the worktree of every session owed or still being judged, as it
keeps a live session's, and of a restored session while it is still stamped, live or just gone, so the record's own snapshot holds
its folder as it dies (#855; every worktree while that folder is not known), and of a session restored on request until it registers, starts nothing, or
its stamp goes (every worktree, while its folder is not known, and across a restart, when only its stamp is left). A folder deleted since is placed under what is left of its path, so it keeps
the worktree it was in; one owed without a folder, one whose place cannot be resolved (a link that
cannot be read), or a record set aside, keeps every worktree.

**A clock set back** (a bad RTC, a VM restored from a snapshot, a year corrected) leaves times in the
record ahead of it. One more than 2 minutes ahead is read as now: an offer is kept, and let go a week
from then. No timer is set more than a day ahead, and one that fires early only looks again, since the
system's timers refuse anything past about 49.7 days and that refusal stopped the host at every start.
How long `hello` says what went (24 hours) and the 10 minutes before a partial notification are
counted on the monotonic clock, so a clock set back stretches neither.
**A clock set forward** more than the 7 days an offer is kept would let every offer go at once, nobody having
seen it. A step the host did not live through is not counted against them (#855): while it runs, a step of more
than 7 days that the monotonic clock did not take; at a start, a record last written more than 7 days
before, which the wall clock cannot tell from a machine off that long, so each offer keeps the time it had left
when the record was written, less 3 hours. While anything is offered the record is written at least every 3 hours,
so the host can have run at most that long after it: days it ran with nothing else to write are never forgiven, and an
offer goes after 7 days the host saw, however often it crashes. A smaller step counts, as days with the machine off do.
Anything else that stops the record from starting, or from being looked at later, is logged and keeps
every worktree for that run; the host goes on serving.

## A Copilot session that stopped taking messages (#687)

Copilot's own host-event watchdog can give up after 120 seconds ("did not acknowledge"), after which the session
no longer takes messages and a background agent's result may be lost. The host treats a Copilot session as deaf on
one of three signals: a reply that stayed unconfirmed while the session was idle; two replies in a row that took
over 20 seconds to be typed; or the "stopped taking messages" attention the host raises for that error.
It then ends the session through the normal stop path and resumes it through the normal resume path, but only when
nothing would be lost: the session is idle, no tool is running, no background work or sub-agent is unfinished, no
question is open, and the screen shows an empty input box. Otherwise it leaves the session alone and logs why.
A session recovered once is not recovered again until it has taken a reply, with no timer involved. A stop that does not end the session is tried again on the next signal. The session is checked again after the screen is read, just before it is ended. The resumed session gets the machine's default launch settings and asks permission as usual: the old permission mode is not carried over, so it is never given wider rights than before. This restores a session that takes messages; it
cannot bring back a result that was already lost. The cause is in the Copilot CLI (github/copilot-cli#5395).

## The log

```
launch 2b6e1f0a received (agent=agency, workspace=Bridge, profile=work; prompt of 812 chars)
launch 2b6e1f0a: worktree: removed finished worktree bridge-20261026-090112
launch 2b6e1f0a: worktree: retained worktree bridge-20261027-164500: a branch is checked out in it
launch 2b6e1f0a: worktree: removed 1 finished; created C:\Users\me\repos\wt\bridge-20261028-131443 at origin/main
launch 2b6e1f0a: new Agency session in 'Bridge' (C:\Users\me\repos\wt\bridge-20261028-131443) profile 'work'
launch 2b6e1f0a: started pid 41208 in C:\Users\me\repos\wt\bridge-20261028-131443 via Agency (session 0f3c1a2b-…)
launch 2b6e1f0a: Agency in Bridge registered as session 0f3c1a2b after 3.4 s
launch 2b6e1f0a: started session 0f3c1a2b
```

Following that stops at a startup question logs `…: pid 41208 was still at a folder-trust question
when last read; stopped watching` (or a Bypass Permissions or hooks-review question).

A trust question logs `… is asking whether to trust the folder; left for a person at the
machine` (or `a person can answer it here or from their devices`) and `…: unconfirmed session …
(Copilot started, and is asking whether to trust …)`; a later press while it shows, `…: busy
(Busy: …)`. An answer from a device logs `folder trust for pwa 1a2b3c4d: trust: enter (if the
screen still shows it) -> Typed ok` and `folder-trust answer 5d0c9f3e from pwa 1a2b3c4d: started`;
a refusal, `folder-trust answer refused from 1a2b3c4d: …`. At start the host logs whether launching
is on and which workspaces are approved, and any problem in `config.json`'s `launch` section.
Prompts and attachment names are never logged, only their length and count.

## Fleet script launch grant

A person at the machine ticks or unticks it in the app (Settings > Script credentials, "Allow launching"); the host command
line no longer does (`scripts grant-fleet` exits 4). Agents and script connections cannot.
The separate `launch:fleet` grant is off for each newly minted credential.
Dispatch also needs the owner's route switch, `agents.fleetLaunch.enabled` (off by default), and is bounded by the fleet caps (see "Fleet launch caps" below);
enabling a credential's grant alone does not enable dispatch.
Set `agents.enabled` true and list workspace labels in `agents.fleet.workspaces`
(empty by default). Fleet launches require an explicitly named agent, permissions and
an approved isolated workspace; they refuse inherited extra arguments, profiles, resumes,
transfers and attachments. A fresh worktree is checked before starting; its worker receives
only `read+reply`, and the durable launch audit records `grant: fleet`.

**`diskLow` (runbook, #2771).** With under 1 GiB free on the profile's disk the host refuses to turn the fleet grant on
(`grants issue`, `scripts grant-fleet`) and refuses every fleet launch (a script's and a grant's), with code `diskLow`, and `host.status` shows
`diskLow: ... MiB free`. Free some space on the profile's drive; the next launch goes through, with no restart. If the free space cannot be read at all
the launch is **not** refused: it is allowed, the log says so once, and `host.status` shows `disk unknown`. Fleet workers are not ended for idling:
a grant-launched fleet worker takes a live slot like any agent-started session. No session is ended for idling today: the
2 hour `agentLaunchedIdleHours` list (`AgentLimits.IdleSessions`, which skips sessions bound with `fleet`) has no caller.
