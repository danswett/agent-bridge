# Roster field and consumer contract

Status: design only; item 1 of [the roster epic][epic]. No host, relay, policy,
credential, deployment or lifecycle change is authorized by this document.
Source baseline: Bridge `e84e72f1d2305637d3c075e9d927061f61ceeb7a`;
Fleet `375fdb644e10cbe9ee745f1bdba43900502c12e7`, Dec 1, 2026 PT.
The inventory includes the epic's field requirements and later seat correction.

## Authority and boundaries

The roster is the single real-time **session-fact read model** for every consumer
below, not a second authority database, command bus or transcript store.
Hosts observe facts; relay/account services retain and distribute authenticated,
scoped projections. A query never opens HA, a file, console, provider connection
or per-machine channel. Producers may read their existing authoritative stores
in the background; consumers may not repair missing roster facts with side reads.
Command authorization, revocation, kill switches, audit and atomic effect fences
remain mandatory; roster metadata never grants launch, stop, urgent or approval rights.

[The anchor design][anchor] supplies disclosure, attribution, CAS, continuation
and node-loss rules. The [18:42 PT clarification][routing-decision] supersedes its
pause on role-addressed routing: display role, stable role ID and routing are
unpaused; holder authority/grants and autonomous succession are still paused.
The [21:45 PT correction][seat-decision] defines each role as a class with several
stable seats and one live holder per seat. `roleId` identifies a seat, not the
class; a successor rebinds that seat without excluding other seats in its class.
This epic replaces its single-record density limit with bounded sharding, not
larger transport frames or silently omitted fields. Names remain display labels;
name lookup resolves an exact execution and must re-fence before sending.

## Decisions and their exact inputs

Paths are relative to a session row unless prefixed `M.` (machine), `V.` (view),
`R.` (indexed receipt), `Q.` (indexed launch request), `S.` (role seat), or
`C.` (indexed subject custody). Every session decision also needs the scope/freshness fence
`V.scope`, `V.generation`, `V.revision`, `V.complete`, field `observations`,
`machine`, `node`, `sessionId`, `activationId`, `machineOnline`, `stale`, `trust`.
Completeness is scoped to the requested machine/page/index key, never every machine.
An absent, gated, unsupported, stale, conflicting or partial value is unknown,
not zero, false, finished, permission or proof of absence.

The native reader's `FleetDecisionFields` applies this rule to its bounded field
allow-list, preserving explicit known false/zero separately from unavailable values.
Machine `sessionsByState` uses the closed-state/error fences below; legacy display
rows are unchanged and cannot supply missing decision observations. This reader
does not add producers, relay admission for the future observation/error schema,
durable error storage, activation binding, or any effect eligibility.

| Consumer / decision | Additional exact roster inputs; refusal behavior |
|---|---|
| Reaper: detect unhealthy/stuck/recycle-needed sessions, escalate rather than end on a health threshold | `state`, `since`, `secondsInState`, `lastActivityAt`, `lastReplyAt`, `compactions`, `transcriptBytes`, `transcriptBytesUnavailable`, `contextUse`, `errorSupport`, `error`, `lastTool`, `turn`, `lastProgressAt`, `wait`; notify the exact `launch.leadSessionId` / `launch.leadActivationId` pair, or resolve `launch.leadRoleId` through its current verified seat/session `roleBinding` and the routing fences below. Missing execution binding is unknown; errored/unknown state never allows ending by default. |
| Reaper: keep a session; determine class and idle eligibility | `displayRole`, `sessionRole`, `sessionRoleTrust`, `lifecycle`, `custody`, `state`, `since`, `errorSupport`, `error`, `openAsks`, `attention`, `unsentLength`, `background`, `owner`, `pr`, `finished`, `assignment`, `completion`, `git`, `stopIntent`, `M.protection`. Errored/unknown state, unknown protection/completion or a lead/person session always stays under default policy. Existing thresholds/reserves are unchanged. |
| Reaper: issue exactly one authorized stop and observe its outcome | Previous row plus `stopIntent`, `ended`; compare activation and producer revision in the existing command gate, persist intent before effect; uncertain intent never retries. Recheck state/error at the effect fence; errored/unknown never qualifies for default ending. Tombstones distinguish an ended execution from lost discovery. |
| Placement: exclude unsuitable/CI-only/protected/offline machines | `M.role`, `M.protection`, `M.connectivity`, `M.discoveryHeld`, `M.eligibility`, `M.launchOffer`, `M.providerState`, `M.clockSkewMs`, `M.complete`; exact requested agent/model/effort/context/workspace offer must exist. Labels do not authorize a launch. |
| Placement: rank headroom and reserve capacity without double placement | `M.load`, `M.capacity`, `M.sessionsByState`, `M.pendingLaunches`, `M.recentLaunchFailures`, `M.runner`, `M.modelWorking`, `M.eligibility`; session `agentKind`, `model`, `displayRole`, `providerScopeKey`; reservation commits outside the read model and returns through it. Unknown load or incomplete aggregate cannot qualify. |
| Launch recovery: resolve one request even before a session exists | `Q.callerScopeKey`, `Q.requestId`, `Q.sourceRequestId`, `Q.machine`, `Q.outcome`, `Q.sessionId`, `Q.activationId`, `Q.permissions`, `Q.registered`, `Q.changedAt`, `Q.expiresAt`, exact-key view coverage and observations. No session-row fence is required until bound; absent/expired/uncertain status never licenses relaunch. |
| Messaging: resolve a unique current target and choose deliver/queue/refuse | `state`, `errorSupport`, `error`, `attention`, `openAsks`, `screenIdle`, `mainInputReady`, `unsentLength`, `unsentHash`, `provenance`, `senderVerified`, `delivery`, `permissionMode`; `M.connectivity`, `M.messaging`. Queueable needs `screenIdle:true`; authorized urgent needs known idle, not necessarily true; both require `mainInputReady:true`. Errored/unknown state never allows delivery or queue admission by default, including urgent; readiness cannot override it. |
| Messaging: prove one message outcome, suppress duplicate/retry, escalate backlog | `delivery`, `lastReplyAt`, `R.messageId`, `R.targetActivationId`, `R.outcome`, `R.at`, `R.reason`, `R.senderVerified`; correlate exact ID, never reply text or latest receipt alone. Unconfirmed is not delivered and never licenses blind resend. |
| Role routing: resolve name/seat ID to the current holder across successors | `name`, `nameSource`, `displayRole`, `roleId`, `roleBinding`, `predecessor`, `successor`, `ended`, `S.roleId`, `S.roleClass`, `S.state`, `S.roleBinding`; seat index validates canonical binding, epoch, expiry and scope; duplicate/unknown/quiescing holders HOLD per seat, not per class. Route to the bound execution, not a guessed title or copied GUID. |
| Role routing: resolve a class and subject to its owning seat, else the least-loaded seat | `S.roleClass`, `S.roleId`, `S.state`, `S.roleBinding`, `S.load`, `C.roleClass`, `C.subject`, `C.roleId`, `C.state`, `C.revision`, `C.expiresAt`, and candidate session `roleId`, `roleBinding`, `ended`, `machineOnline`, `stale` plus the common execution fence; complete class/custody/load coverage and the routing rules below are required. No custody match must be proven, not inferred from a missing/gated record. |
| Chief/watcher: count role/model capacity; detect missing, waiting, idle or unhealthy owners | `displayRole`, `model`, `state`, `since`, `lastActivityAt`, `lastReplyAt`, `attention`, `openAsks`, `wait`, `errorSupport`, `error`, `compactions`, `transcriptBytes`, `contextUse`, `launch`, `roleBinding`, `ended`, `S.roleClass`, `S.roleId`, `S.state`, `S.roleBinding`, `S.load`; counts distinguish classes, seats and live holders using complete scoped aggregates, never name regex. Count errored/unknown separately, never as idle capacity or default ending/delivery eligibility. |
| Chief/watcher: route work, delivery evidence and blockers to the right owner | `state`, `errorSupport`, `error`, `owner`, `assignment`, `completion`, `statusRef`, `launch`, `roleId`, `roleBinding`, `custody`, `git`, `delivery`, plus the class/subject routing inputs above; repo-qualified issue/PR and exact head are required, not just integer `pr.number`. Errored/unknown targets HOLD default delivery/ending; escalate to a separately verified eligible lead, never bypass the target's state. PR/CI provider adapters publish bounded evidence before it affects a session decision. |
| Dashboards/PWA: show/sort/filter session cards, role groups, age, health, queue and end state | `name`, `nameSource`, `displayRole`, `roleId`, `roleBinding`, `agentKind`, `model`, `effort`, `contextTier`, `contextUse`, `state`, `since`, `lastActivityAt`, `lastReplyAt`, `attention`, `openAsks`, `error`, `wait`, `compactions`, `transcriptBytes`, `delivery`, `ended`; unknown/stale is visible, never hidden as an empty fleet. |
| Dashboards/PWA: machine tiles, placement explanation, usage/quota/update warnings | `M.name`, `M.role`, `M.hostVersion`, `M.connectivity`, `M.complete`, `M.discoveryHeld`, `M.load`, `M.capacity`, `M.sessionsByState`, `M.runner`, `M.providerState` including `windows`, `M.update`, session `usage`, `providerScopeKey`; dedupe allowance by opaque scope/window key, never sum it once per session. |

Conversation rendering, prompt/approval bodies and queue item previews remain
separate, authorized content reads, not decision inputs. They cannot supply a
missing health, identity, routing, completion or eligibility fact.

## Typed field inventory

`H` = owning host producer (including a background provider/project adapter);
`R` = authenticated relay/account-service projection or its local verified reducer.
R never invents host observations or elevates a host claim into person authority.
`n32`/`n64` are nonnegative signed 32/64-bit integers (lossless decoding);
`pct` is finite 0..100; `time` is validated UTC RFC3339; durations use milliseconds
unless named otherwise. `id` is a validated typed opaque ID, <=128 printable ASCII
characters; `uuid` is canonical lowercase UUID (role IDs use the existing v4 type);
`sha` is validated 40/64 lowercase hex; `sha256` is exactly 64 lowercase hex.
No filesystem path is an `id`.
Objects are closed; arrays/maps are explicitly bounded and paged where necessary.
Nested members below have the parent row's producer, freshness and privacy limit.

Freshness profiles are required target behavior, not claims about today's hosts:

| Code | Rule for every member using it |
|---|---|
| E | Observe after each committed event, publish within the existing 2-second coalescing interval; re-observe at least every 20 seconds; invalidate after 60 seconds or disconnect/gap. Event-time values never advance on heartbeat. |
| S | Safety/composer/in-flight observations expire after 3 seconds, matching [LaneScreens][screens]; refresh/publish independently of the 20-second heartbeat, at most 2 seconds apart while needed. Unknown blocks the dependent effect. |
| L | Sample load at least every 10 seconds, expire at 30 seconds; retain original sample time, not fetch/read time. |
| V | Versioned metadata/binding valid only at its committed revision; re-confirm backing revision within 60 seconds and on scope/activation change. Expired/revoked binding is invalid immediately, regardless of heartbeat. |
| U | Meter/provider measurement expires at the earlier of its declared expiry/reset/auth expiry and 5 minutes. Failed refresh publishes unknown/error with attempt time, not old success with a new stamp. |
| T | End event is immutable and retained 15 minutes; never appears as a live slot/route. Removal of the tombstone does not imply a successor exists. |

Privacy: `A` = same-account authorized metadata with explicit sharing consent;
`C` = additionally `include:"content"` for human text/topology references;
`P` = C plus project read scope; `U` = existing usage authorization plus project
scope where attributed; `D` = target/sender-scoped delivery authorization.
New sharing defaults OFF, including relay-visible metadata; include gates alone
do not hide data from the relay. Never publish secrets, credentials, raw account
identities, paths, prompts, tool arguments, transcript/question/reply text.

Today: **Y** = `fleet.list` exposes a value, not necessarily with the target gate;
**W** = wire/parser support only, missing
or partial host production; **L** = local session/protocol/store only; **G** = gap.
Each non-Y row is a gap to close, not permission to synthesize a default.
Sources [FL], [SE], [SS] are the mandatory baseline; [FP]/[RF] verify publication
and relay admission. New names below are proposed contract paths, not shipped APIs.
Privacy codes are target limits. Today only session name is content-gated:
owner/PR evidence and machineName are account-readable [FL]. Narrowing those to
C/P requires a versioned projection/capability and migrated authorized consumers,
not silently changing the legacy reply. Existing sharing/authorization never widens.

`activationId` is a host-generated random UUID, durably bound to full session UUID,
host device identity and exact process identity/start evidence. It is stable only
while that same process binding can be revalidated; a new process, restore,
resume-as-new-process or uncertain binding gets a new activation, even for the
same session UUID. Host restart alone preserves it only with durable proof of the
same surviving process. Never derive it from a second-precision timestamp or copy
it from a workspace. Role continuation must explicitly rebind; stop intents and
receipts retain their original activation and cannot affect a replacement.

### View, identity and lifecycle

| Field | Type | Producer / freshness / privacy | Today and source |
|---|---|---|---|
| `V.scope`, `V.generation`, `V.revision` | `id`, `id`, `n64` | R / V / A | W: internal account/connection fences exist; no uniform public snapshot fence [FL][pages]. |
| `V.complete`, `V.page` | `bool`; `{snapshot:id,index:n32,next:id?,complete:bool}` | R / E / A | W: reply paging exists, but whole-machine packing and truncated publication cannot recover missing rows [pages][FP]. |
| `machine`, `node` | device ID; `agent_bridge_` + 16 hex | H, R validates binding / E / A | Y [FL]. Short node collisions must not substitute for full identity. |
| `sessionId`, `activationId` | `uuid`; `uuid` | H / E / A | W/G: session UUID parsed and returned by find, not list; no explicit execution activation in list [FL]. |
| `machineOnline`, `stale`, `trust` | `bool`, `bool`, closed trust tag | R / E / A | Y/W: offline forces stale; stale and trust can be absent, absence is not verified [FL][SE]. |
| `name`, `nameSource` | ASCII 1..64; enum person/launcher/import | H / V / C | Y/G: name comes from host FleetNames, not workspace title; source missing [FP]. Explicit import only; person override wins. |
| `displayRole` | enum lead/builder/reviewer/helper/manual | H / V / A | G; do not infer from names. Existing role is not this taxonomy [FL][SS]. |
| `sessionRole`, `sessionRoleTrust` | enum one-shot/lead; verified/untrusted | H, R derives trust / V / A | Y/W: capability-gated role producer and read projection exist; unknown for legacy/unbound launches [FP][FL]. Hints may block, never grant an effect. |
| `roleId` | `uuid` v4, stable seat ID equal to `S.roleId` | H relays adopted binding, R verifies / V / C | G: unused wire type exists, not an operational role system [role]. One class may have several distinct roleIds [seat-decision]. |
| `roleBinding` | `{roleId:uuid,holderSessionId:uuid?,activationId:uuid?,holderEpoch:n32,state:active/quiescing/revoked/noHolder,expiresAt:time,proofRef:id,verified:bool}` | R from existing authenticated adoption/continuation authority / V / C | G; reuse canonical claim and verification, not title-based authority [role]. Uniqueness and epoch/revocation fences are per seat and survive a host leaving; the bound roleId must match the seat/session projection. Active/quiescing requires both execution IDs; noHolder has neither. |
| `predecessor`, `successor` | `{sessionId:uuid,activationId:uuid,bindingRef:id}` or `{state:none}` | R verified continuation / V / C | G [role]; no autonomous succession or rights inheritance. |
| `agentKind`, `cliVersion`, `hostVersion` | Copilot/Claude/Codex/unknown; bounded version strings <=64 | H / E / A | L: Agent exists in Session; fleet list projects `agentKind` once `rosterExecutionIdentityV1` flips (#8544), the versions not [SS][FL]. |
| `launch` | `{requestId:uuid,launcherKind:person/agent,launcherSessionId:uuid?,launcherActivationId:uuid?,grantId:uuid?,leadSessionId:uuid?,leadActivationId:uuid?,leadRoleId:uuid?,at:time}` | H from committed launch provenance / V / C | G in fleet list; local launch ledger is not roster evidence [launch]. Paired execution references follow [the anchor][anchor]; IDs are attribution only, never reusable grants. |
| `state`, `since`, `secondsInState` | closed enum working/waiting/idle/ending/errored/unknown; `time`; `n64` seconds | H derives state/time from observations and durable error, R derives age / E / A | Y/G [FL]: legacy four-state projection exists; errored/unknown normalization below is a host gap. No invented state transition from a transcript file timestamp. |
| `startedAt` | `time` | H process-bound launch observation / E / A | W: published but discarded by FleetSession/list projection [FP][FL]; Session.StartedAt is local [SS]. |
| `lifecycle` | `{class:persistent/reviewer-once/builder-assignment/manual,policyRef:id,endWhenIdle:bool,keepAlive:bool,protected:bool}` | H from person-approved policy / V / A | G [FL][SS]; never infer unprotected from an absent flag. |
| `custody` | `{held:bool,private:bool,keep:bool,protected:bool,policyRef:id}` | H from committed custody policy / V / P | G; local Reaper demands explicit false protections [reaper]. No private-work details. |
| `stopIntent` | `{id:uuid,state:none/reserved/attempted/unconfirmed/ended,revision:n64}` | H durable stop journal, R projection / E / A | G; consumers currently inspect reservation/prior-attempt files [reaper-live][autoend]. Known none must be explicit. |
| `ended` | `{state:live}` or `{state:ended,at:time,reason:idle-reap/owner/crash/credit/unknown}` | H, R retains tombstone / E for live, T for ended / A | G: ended rows currently disappear; no retained reason in list [FP][FL]. Known live needs explicit process-bound evidence, not an absent tombstone. |

An agent launcher's session/activation pair and the lead's pair are known only
when both members are verified from committed provenance; missing or partial
bindings stay unknown. A person launcher has no launcher execution pair.
Direct escalation re-fences the recorded lead pair, never just its session UUID.
A replacement activation is not that lead: successor routing must resolve
`launch.leadRoleId` through the current verified role binding and seat-routing
rules, without rewriting historical launch attribution or inheriting grants.

Native today (#6866 slice 3, audit R10): the host's committed launch
provenance records `leadSessionId` for a new launch whose authenticated caller
is an `agent:` principal (never a script or person), and `leadRoleId` only when
that session holds exactly one live, canonical role seat on this host at
launch. A resume keeps the lead it already had. The lead notice resolves
`leadRoleId` with the same verified-holder rule as `fleet.find {roleId}`
(no error, a session-ID holder, epoch at least 1, the same roleId). If no
holder is verified, it falls back to the exact recorded lead session only
while that session is live here; otherwise the notice is undeliverable. It
never falls back to a name. Without `leadRoleId` the notice goes to the exact
lead session, as before. Today the only native consumer is the Reaper's
stale-policy dry run: each `notify-session` intent in its receipt carries
`target` or `undeliverable`, plus `targetRoleId` when the seat's holder was
used or nobody could be reached;
an undeliverable reason is logged, and nothing is sent. Not yet native:
publishing `launch` in the roster, `leadActivationId`, liveness of a lead on
another host, and the fleet stall alarm, live Reaper and auto-end consumers.

### Health, assignment, model and usage

| Field | Type | Producer / freshness / privacy | Today and source |
|---|---|---|---|
| `observations` | map of each exact field path to `{observedAt:time,revision:n64,source:host-observed/relay-supplied/person-verified/provider-verified,quality:known/unknown/partial,expiresAt:time}` | H per measurement, R per derived field / respective profile / same gate as field | G: per-field stamps required; use shared bounded group envelopes only when all members were measured together [SE][FP]. |
| `observedAt` | `time` | H / E / A | Y/W: current publisher sets publication time for attention/open asks, not per-field measurement time [FP]. Keep legacy meaning; do not refresh unrelated evidence. |
| `lastActivityAt`, `lastReplyAt`, `lastProgressAt` | `time` each | H event intake / E / A | L/W/G: Session.UpdatedAt exists but is not necessarily agent progress; lastReplyAt accepted, not produced by FP [SS][SE][FP]. Actual tool/output/turn progress only. As produced (#5728): lastActivityAt includes the person's prompts and answers, so it is never proof the agent progressed; lastProgressAt is the agent's own output or tool request, absent where the parser cannot say. |
| `attention` | `{kind:none/question/approval/trust/permission/unknown}` | H / E / A | Y/W: current producer collapses several waits/errors to unknown [SE][FP]. No question text. |
| `openAsks` | `n32` | H / E / A | Y: pending prompts including delegated asks [FP][SE]. |
| `unsentLength`, `unsentHash` | `n32`; lowercase SHA256 hex | H composer observation / S / A | W: accepted evidence, no FP producer [SE][FP]. Hash is sensitive correlation metadata, never a body or an authorization proof. |
| `screenIdle`, `mainInputReady` | `bool` or unknown, independently | H screen/session observation / S / A | L: [LaneScreens][screens] maps idle to session idle with no question AND no screen-observed working turn; readiness means its reader accepted one complete, empty, main input box outside shell/vim-normal mode. Missing/ambiguous screen is unknown; draft, shell, vim-normal, misplaced/cut-off box or unverifiable narrow working mode cannot be ready [input-box]. Neither state nor zero unsentLength proves readiness. |
| `provenance`, `senderVerified` | `{source:host-observed/relay-supplied,sendMarker:bool?,unsentHash:sha256?}`; `bool` or unknown | H/R with original source / S / D | W: accepted only, not produced by FP [SE][FP]. Sender identity is verified by existing channel rules, not a label. |
| `compactions` | `n32` | H parser counter / E / A | Y: Activity.Compactions publishes through rosterSessionHealthV1 to fleet list JSON; unknown omitted, measured zero preserved [SS][FL][FP][RF]. |
| `transcriptBytes`, `transcriptBytesUnavailable` | `n64`; closed unavailable reason | H transcript-stat producer / E / A | Y/W: Session transcript size/reason publishes through rosterSessionHealthV1 to fleet list JSON; observation envelopes remain a gap [SS][FL][FP][RF]. No path/text/stat side read by consumer. |
| `model`, `effort`, `contextTier` | bounded option IDs <=64 each | H agent/session metadata / E / A | Y: Session.Model/Effort/Context publish through rosterSessionHealthV1 and fleet list JSON; model retains its existing rosterModelContextV1 gate too [SS][FL][FP][RF]. |
| `contextUse` | `{windowTokens:n64,usedTokens:n64,percent:pct,coverage:complete/partial/unknown}` | H structured agent measurement / E / A | G: Session.Context is an option/tier, not current token use [SS]. No byte-to-token estimate presented as measurement. |
| `errorSupport` | closed enum durable-v1/unknown | H explicit contract capability / E / A | G: durable-v1 declares the closed-state and durable-error rules below; absent/unrecognised support is unknown, never inferred from host version. |
| `error` | null or `{kind:error/sign-in-needed/not-responding,category:other/auth/rate/quota/model/network,code:other/auth/rate/quota/model/network/sign-in-needed/not-responding,provider:id?,since:time,retryAt:time?}` | H structured error intake, durable activation-bound record / E for current projection / A | L/G: Session.Attention has structured errors; roster loses them [SS][SE][FP]. kind/category/code are closed enums; never raw error/account text or free-text detail. |
| `lastTool`, `turn` | `{kind:id,state:running/done/failed,startedAt:time,endedAt:time?}`; `{id:id,startedAt:time,running:bool}` | H tool/turn events / S / A | L/G: Activity has CurrentTool/Turn; no roster timing summary [SS]. kind is a closed normalized tool category, no arguments/summary text. |
| `background` | `{runningTools:n32,runningShells:n32,runningAgents:n32,unagedRunning:n32}` | H / S / A | L: BackgroundUnaged is host-only; aged display count must not hide a running shell from ending [SS][reaper]. |
| `wait`, `permissionMode` | `{kind:none/ask-user/approval/trust/permission/ci/lock,ref:id?,since:time}`; allow-all/ask/unknown | H structured observations / E / A | L/G: Session.WaitingOn is a delegate ID, not this reason enum; no roster permission mode [SS][launch]. Never auto-answer waits. |
| `owner`, `pr`, `finished` | `{state:unknown}` or owner `{state:known,principal:string<=128}` / PR `{state:none}` or `{state:known,number:n32>0}` / finished `{state:known,value:bool}` | H / E / target owner C, PR P, finished A | Y/W: today all A; emitted only when known, no PR repository/terminal proof [SE][FP][FL]. Versioned gate migration required. |
| `assignment` | `{repository:id or owner/name label (fleet-registry-extension.md),provider:github/ado/other,issue:id?,pr:{number:n32,state:open/merged/closed/unknown,head:sha,ref:id}?,branch:string<=128,head:sha,worktreeId:id,worktreeInUse:bool,revision:n64}` | H committed work claim plus provider adapter / V (PR outcome E) / P | L/G: Session.Repository/Branch/Cwd exist; roster has only integer PR evidence [SS][SE]. Worktree ID replaces path; it conveys no ownership permission. |
| `completion` | `{sessionId:uuid,activationId:uuid,requestId:uuid,assignmentRevision:n64,provider:github/ado/other,repository:id or owner/name label (as assignment),head:sha,prRef:id?,deliveredAt:time?,verdict:clean/not-clean/unknown,verdictAt:time?,workComplete:bool,openOwnedPr:bool,evidenceRef:id}` | H verified completion/provider adapter / E / P | G; Quality files and PR-body guesses currently supply these [autoend][reaper]. Correlation rules below are mandatory; finished alone cannot prove containment or terminal work. |
| `git` | `{clean:bool,published:bool,contained:bool,midOperation:bool,head:sha,remoteHead:sha,unpushed:n32,stashCount:n32}` | H background worktree/provider observation / S / P | G: Reaper consumes local git proof today [reaper][reaper-live]. No branch paths, diffs or filenames. |
| `statusRef` | typed opaque artifact ID | H committed assignment / V / P | G; never an absolute/synced-file path; no dereference to decide a session fact. |
| `usage` | <=4 `{provider:id,unit:tokens/credits,used:n64,scale:n32,windowId:id,coverage:complete/partial/unknown}` buckets | H metering reducer / U / U | G: per-activation session-lifetime totals; local AgentUsage is allowance, not session spend [usage]. Dedupe events; never divide quota across sessions or fabricate prices. |
| `providerScopeKey` | `id` | H authenticated provider binding / U / U | G: exact join to M.providerState.scopeKey, never guess from model/agent or expose provider account identity [usage]. |

Completion is usable only in the same scope/view with `sessionId`/`activationId`
equal to the session row, `requestId` equal to its verified `launch.requestId`,
and `assignmentRevision`, `provider`, `repository`, `head` equal to the current
`assignment.revision`, `.provider`, `.repository`, `.head`. When `assignment.pr`
is present, `prRef` is required and must equal `assignment.pr.ref`, with
`head == assignment.pr.head`; omitted PR correlation stays unknown.
Unknown PR state cannot prove terminal work or `openOwnedPr:false`; builder ending
requires the exact assigned PR's known terminal provider evidence. A reviewer
without an assigned PR still needs the verified work claim's revision and head;
omitting `prRef` never proves absence of an open owned PR.
The producer verifies `evidenceRef` against that entire binding, not a name,
bare PR number, latest verdict or a consumer dereference of an artifact.
Builder containment also requires fresh `git.head == assignment.head == completion.head`;
`git.contained` must prove that same head is contained in the observed `git.remoteHead`
(which may be a later commit). A mismatch or unknown makes completion/containment
unknown for ending, even before slower assignment metadata is re-confirmed.
Every assignment-binding change, including repository/PR/head/worktree changes,
advances `assignment.revision`. Publish any scope, execution, request or assignment
binding change atomically with invalidation of the old completion: all completion
facts become unknown for Reaper/AutoEnd until evidence for the new binding is
verified. Missing/gated/partial/mismatched bindings also mean unknown; E freshness
or a heartbeat cannot revive old evidence. Recheck the binding and producer
revision at the stop effect fence; a changed binding keeps the session.

### Closed state, error recovery and legacy mapping

[The Dec 4 owner direction][error-decision] requires deterministic state lookup,
not parsing error text. `state` has exactly six values; consumers normalize every
absent or unrecognised state to `unknown` and fail closed. Producers older than
this contract publish only working/waiting/idle/ending; none proves health by itself.
Lookup activity is a hint, not a state: a host-minted `fleet.find` row known only from
authenticated message activity reads `unknown` with `activity` ([Decision 4][d4]).

Apply these rules in order at one scope/view/activation and producer revision:

1. An absent/unrecognised published state, unsupported `errorSupport`, or missing,
   gated, partial, conflicting or expired support/error evidence yields `unknown`.
   These are schema/error fences, not activity-state freshness requirements.
   An old producer's absent error means unknown, not healthy.
2. With fresh `errorSupport:durable-v1` and valid error evidence, an error present
   and not explicitly cleared yields `errored`, overriding working/waiting/idle/
   ending activity, including missing, stale or conflicting activity observations.
   Common scope/execution fences still apply. `since` is `error.since`; restart,
   heartbeat or replay cannot reset it. `error.kind/category` carry the specifics.
3. `code` is deterministic: sign-in-needed/not-responding kinds use that same
   code; kind error uses its category as code. Unknown enum members, mismatched
   code or an errored state without a valid error yield `unknown`, not a default.
4. Fresh supported `error:null` explicitly means no error known, not proof of
   general health; only then may a fresh working/waiting/idle/ending observation
   determine state. Omitted error remains unknown even with declared support;
   explicit null and its known host observation are required, never a side read.
5. A legacy `awaitingAnswer` state is an alias for `waiting` with a form `wait`
   axis ([Decision 4](roster-enrichment-decisions.md#decision-4-state-vocabulary));
   readers normalize it, and it never adds a seventh state.

The owning host persists `{kind,category,code,since}` and its committed revision
in a durable record keyed by `activationId`, under the existing execution binding.
Commit error and derived state coherently before publication. Preserve the record
across host restart and registry replay; a surviving process must retain its
durably proven activation. A new/uncertain activation cannot inherit that error
or a prior no-error observation. Consumers still read only the roster.
The host-local mint/persist store exists:
`src/AgentBridge.Host/Fleet/FleetActivations.cs` keys by pid and exact start.
The host-local durable error store exists too: `DurableSessionErrors.cs` beside
it keys `{kind,category,code,since}` and revision by `activationId`; only Clear clears.
The publisher fills both and publishes them under `rosterDurableErrorV1` (roster.md "Durable errors"), dark in production.
Its revisions never fall below Unix ms x 1000, but once its file is lost the fence is only
as good as the clock (a reopen within the same millisecond, or a clock moved backwards, can
regress it). So the store carries a random generation, saved before use and new whenever its file is missing or unusable,
and each activation records the generation it was minted under: one minted under another generation (its record may be
what was lost) never gets an initial no-error-known and stays unknown until a new process.

Clear an existing error only on an explicit structured recovery observation for
that same activation, durably committing a later recovery revision before
publishing no error known. Retain the recovery fence through replay/checkpoint
horizons; older errors cannot resurrect after recovery. Initial no-error-known
also requires an explicit host observation. Omission, reconnect, heartbeat,
retryAt passing or freshness expiry is never recovery. Expired E evidence makes
state/error unknown for decisions while retaining the durable error, not clearing
it or advancing its original `since`; revalidation republishes the retained error
unless explicit recovery has committed. No `detail` member or free-text detail
is allowed; any future detail needs a separately reviewed bounded redacted ID,
never raw error/account text.

### Role seats and subject custody

S and C are bounded/paged account-service roster projections, independent of live
session rows. A vacant seat and its custody must remain visible after holder loss.
They use V fences and per-field observations; a missing holder is not a missing seat.
`roleClass` is a registered class key, separate from the coarse `displayRole`.

| Field | Type | Producer / freshness / privacy | Today and source |
|---|---|---|---|
| `S.roleId`, `S.roleClass`, `S.state` | `uuid` v4; `id`; open/closing/closed | R from committed seat registry / V / C | G [seat-decision]; many seats per class, stable across successors, one class per seat. A person device opens a seat, and so may a host for a catalog role at launch (owner ruling, Dec 12; #6866): its `roleId` is `RoleSeatId.For(roleName)`, a v4-shaped UUID from SHA-256 of the trimmed, case-folded catalog role name, so every host opens the same seat. No other scaling authority is supplied here. |
| `S.roleBinding` | same closed object as session `roleBinding`, with matching `roleId` | R canonical adoption/continuation projection / V / C | G [role][seat-decision]; one live holder per seat, not per class. Session and seat projections must agree at the binding revision. |
| `S.load` | `{assignedSubjects:n32,queuedMessages:n32}` | R complete custody index plus H current-holder delivery summary / E / P plus D | G [seat-decision]; count distinct known assigned C subject keys and current-holder queued messages at the view revision; incomplete/gated/stale counts are unknown, never zero. Counts do not declassify contributing records. |
| `C.roleClass`, `C.subject` | `id`; `{kind:pr/issue,provider:github/ado/other,repository:id,number:n32>0}` or `{kind:lane,namespace:id,key:id}` | R committed subject-custody registry / V / P | G [seat-decision]; exact class-qualified subject key, not title regex, bare PR number or session-local owner map. Lane namespaces are scope-qualified. |
| `C.roleId`, `C.state`, `C.revision`, `C.expiresAt` | `uuid` v4; assigned/released; `n64`; `time` | R committed custody projection / V / P | G [seat-decision]; assigned maps the subject to one seat of C.roleClass; released retains its former seat ID. Verified expiry/revision and same-scope seat membership required. Expired/conflicting custody is unknown, not unowned. |

Only a committed authorized release/reassignment retires custody; a terminal
issue/PR alone does not. A verified released record proves no current assignment
at that revision, is a proven no-match for fallback and is excluded from
`assignedSubjects`; its former seat is not consulted. Expiry without confirmed
release is unknown and invalidates affected custody/load proofs until refreshed.
Retain release revisions through outstanding snapshot/cursor horizons so an old
assignment cannot be resurrected by deletion. Class addressing adds no P/D rights:
the resolver needs existing project and per-candidate delivery-summary read scopes
for every load comparison; missing scope HOLDS, never authorizes wider disclosure.

Phase 1 custody store ([issue 6865](https://github.com/danswett/agent-bridge/issues/6865), Eng ruling A, Dec 12 2026):
`src/AgentBridge.Relay/SubjectCustodyRegistry.cs` keeps one record per account, class and typed subject.
Assignment is compare-and-swap on the caller's revision, to an open seat of that class in the same
account. Expiry reads unknown, a release proves no-match and keeps its former seat, and records are
never deleted. It has no grants, permission or succession, and stays in memory and unwired until
the projection and role routing (#6866) consume it.

A class-addressed message carries the exact typed subject when applicable. Resolve
that class/subject custody key first, then its seat's current verified active holder.
Only a complete, authorized no-match permits fallback (or a class message with no
subject): choose an open seat with a verified active live holder by the smallest
lexicographic `(S.load.assignedSubjects,S.load.queuedMessages,S.roleId)` tuple.
This contract's load order and stable ID tie-break make fallback deterministic.
All candidates' eligibility and eligible seats' load must be known, fresh and
complete at one view revision; unknowns HOLD rather than bias selection toward
another seat. A known closing/closed seat, quiescing/revoked/noHolder binding or
binding with verified elapsed expiry, or a known-ended/offline holder, is ineligible
for fallback. Known-offline requires fresh E relay presence with `machineOnline:false`;
known-ended requires a verified, unexpired T tombstone for the bound activation,
both at the current view revision. These negative proofs permit exclusion despite
offline-forced session `stale`, never qualification of a live target. Otherwise
absent/expired/conflicting liveness, stale live-target evidence or seat/session
binding disagreement HOLDS; an expired observation is not a known-ineligible seat. Assigned custody pointing
to any ineligible/unavailable seat, unknown holder or conflicting binding HOLDS,
never falls through to another seat. Direct seat routing needs its exact-key proof,
not unrelated seats' load/custody. Recheck custody revision and seat binding
epoch/revocation/activation before send; a changed selection requires fresh resolution.
Successor rebinding keeps seat custody but cannot transfer grants or confer rights;
existing command authorization and the paused authority/succession boundaries remain.

### Delivery, machine and index records

`M` is keyed by exact device ID; no machine display-name joins. Indexed receipt
and launch-request records are bounded/paged roster projections, not full journal payloads.

| Field | Type | Producer / freshness / privacy | Today and source |
|---|---|---|---|
| `delivery` | `{enabled:bool,queueDepth:n32,oldestQueuedAt:time?,lastDelivered:{messageId:uuid,at:time}?,lastFailed:{messageId:uuid,at:time,reason:id}?,busyRetryExhaustions:n32,acceptsUrgent:bool,journalCertain:bool}` | H scheduler/journal / E; admission S / D | G: scheduler/journal exists, no roster summary [lane][journal]. Oldest null only for known empty; summaries cannot prove any other message outcome. |
| `R.messageId`, `R.targetActivationId`, `R.outcome`, `R.at`, `R.reason`, `R.senderVerified` | `uuid`; `uuid`; queued/delivered/failed/unconfirmed/refused; `time`; closed reason; `bool` or unknown | H committed journal, R exact-ID index / E / D | G in roster; journal State(session,id) is today local [journal]. Retain through existing message expiry/idempotence horizon, never expire a pending item into delivered. |
| `doorbell` | the closed code `doorbellOff:readerUnproven`, absent when proven or unknown | H mailbox route (MailboxDelivery.DoorbellOff) / E / A | Y: published under `rosterDoorbellV1`; never on a Codex row; listed on live rows only; display only, never stamped (#8544). |
| `Q.callerScopeKey`, `Q.requestId`, `Q.sourceRequestId`, `Q.machine` | opaque `id`; `uuid`; nullable `uuid`; device ID | H committed launch journal, R authenticated index / E / C plus existing caller/target launch-status authorization | G in roster: [LaunchStatusLedger][launch-status] keys by principal/request and retains source-request aliases. Publish only verified same-scope aliases; no raw principal or credential. |
| `Q.outcome`, `Q.sessionId`, `Q.activationId`, `Q.permissions`, `Q.registered` | starting/started/unconfirmed/failed/refused/busy/unknown; nullable `uuid`; nullable `uuid`; ask/allowAll/unknown; `bool` or unknown | H launch outcome and registration observer / E / same as Q key | G: local ledger has outcome, nullable session/permissions and registration projection [launch-status][launch-status-read]. No fabricated session/activation before binding; registered true requires exact session/activation proof, not outcome alone. |
| `Q.changedAt`, `Q.expiresAt` | `time`; `time` | H durable outcome revision/retention / E / same as Q key | G: preserve the existing 15-minute result horizon from outcome time [launch-status]; heartbeat cannot extend it. Status retention is not command dedupe retention. |
| `M.name`, `M.hostVersion` | display string <=64; version <=64 | H, R account-bound name / V / target name C, version A | Y/L: machineName is A today, needs versioned C migration; host version only in MachineInfo [FL][SS]. |
| `M.role`, `M.protection` | general/agents/coordinators/ci-only/control-plane; `{isVm:bool,ownerLaptop:bool,protected:bool}` | H person-declared settings / V / A | L/G: MachineInfo.Role/local Reaper config, absent from FleetListMachine [SS][reaper][reaper-host]. |
| `M.connectivity`, `M.clockSkewMs` | `{hostOnline:bool,relayOnline:bool,lastSeen:time}`; signed int64 | R transport presence plus H heartbeat / E / A | Y/G: state/lastSeen exist; independent connectivity/skew evidence missing [FL][RF]. Excess/unknown skew invalidates time-dependent admission. |
| `M.complete`, `M.discoveryHeld` | `bool`; `{held:bool,reason:id?}` | H page manifest/discovery, R verifies coverage / E / A | Y/L/G: complete from single-record truncated flag; no page coverage or held reason [FL][FP][reaper-host]. |
| `M.load` | `{cpuPercent:pct,cpuPeakPercent:pct,cores:n32>0,runQueue:n32,runQueueAvg:finite>=0,runQueueMax:n32,availableMemoryMiB:n64,totalMemoryMiB:n64,diskFreeMiB:n64,diskPressure:pct}` | H sampler / L / A | L/G: FleetLoadRecord has CPU/queue/free memory/session count; not roster; disk/total memory need projection [load]. |
| `M.capacity` | `{cpuLimit:pct,minFreeMemoryMiB:n64,minFreeDiskMiB:n64,maxSessions:n32,sessionCostMiB:n64,pendingCpuPenalty:pct,policyRef:id}` | H approved placement policy / V / A | G: consumer currently reads config/capacity snapshots [placement][dispatcher]. Capacity is policy, never a wire session-count cap. |
| `M.sessionsByState` | closed map working/waiting/idle/ending/errored/unknown to `n32` | H full discovery, R verifies normalized aggregate revision / E / A | Y/G: list exposes bounded native counts for fresh, online, complete machine snapshots [FL]; producer decision observations and relay aggregate-revision verification remain gaps. Unsupported/unrecognised states count as unknown, never idle. Idle is visible but consumes no publication/admission slot cap; errored/unknown never proves spare capacity, and running background work still counts as load. |
| `M.pendingLaunches`, `M.recentLaunchFailures` | `n32`; `{count:n32,attemptWindow:n32,since:time}` | H/service launch reducer / E / A | G: pending/live launch journals supply them today [dispatcher][placement]. Pending requests must be visible before session registration. |
| `M.runner` | `{online:bool,busy:bool,running:n32,capacity:n32}` | H runner adapter / E / A | G [FL]; no runner names, jobs, logs or credentials. |
| `M.eligibility` | `{settingsEligible:bool,workspaceEligible:bool,held:bool,reason:id,policyRef:id}` | H approved settings / V / A | G: native placement accepts separate eligibility input, not roster [native-placement]. |
| `M.launchOffer` | pages of <=16 `{agentKind:id,providerScopeKey:id,launchRequest:bool,models:id[],efforts:id[],contexts:id[],workspaces:id[],permissions:id[]}`, <=16 IDs per nested array; paginate continuation, never truncate | H native launch options and effective launch policy / V / C for workspace IDs, A otherwise; providerScopeKey U | W/G: internal FleetMachine.Launch exists; not FleetListMachine projection [FL][FP]. Preserve FleetLaunchOffer.LaunchRequest and FleetLaunchAgent's model/effort/context choices [launch-offers]. Workspaces are configured IDs, never paths; continuation rules below. |
| `M.messaging` | `{enabled:bool,remoteEnabled:bool,readOnly:bool,reason:id?}` | H effective settings / V / A | G [FL]; projection is advisory, never bypasses live effect guards. |
| `M.modelWorking` | paged `{model:id,working:n32,maxWorking:n32,policyRef:id}` | R deduped complete counts plus approved policy / E / A | G: Fleet placement takes ModelUsage/ModelLimits separately [placement]. One snapshot fences concurrent reservations. |
| `M.providerState` | <=8 `{provider:id,scopeKey:id,state:ok/exhausted/auth-expired/unavailable/unknown,remaining:n64?,unit:id?,authExpiresAt:time?,resetsAt:time?,windows:window[]}` | H existing usage/auth provider, R dedupes scope / U / U | L/G: AgentUsage has measured allowance/windows/error, not roster or reliable auth expiry [usage][SS]. Opaque account-scoped key only; no token/account identity. Windows use the bounded definition below. |
| `M.providerState.windows` | pages of <=6 `{key:id,percent:finite>=0,measuredAt:time,startsAt:time?,resetsAt:time?}` per scope; never truncate | H measured allowance windows, R scope/window dedupe / U for availability; retained display below / U | L/G: percent is measured usage, possibly >100, not session spend or derived from remaining. [Claude][claude-windows] supplies percentage-only session/weekly/model windows; absent amounts/reset times stay unknown [usage]. |
| `M.update` | `{channel:id,installedVersion:string<=64,availableVersion:string<=64?,state:idle/checking/downloading/ready/installing/failed/unknown}` | H updater / E / A | L: PWA probes update/hello separately [pwa-fleet]; not roster [FL]. |

Offer continuation identity is `(M device ID,agentKind,providerScopeKey,V.page.snapshot)`;
use `V.page` plus revision-bound manifest coverage to union each choice array
across that offer's pages, deduplicating IDs. Repeated `launchRequest` must agree.
Missing, mixed-revision or conflicting pages make the offer incomplete/unknown,
not empty or a proved exclusion. Only a complete offer with `launchRequest:true`
and all requested choices can qualify placement; no silent tuning downgrade.
`permissions` is a producer gap: project accepted `ask`/`allowAll` modes from
effective host launch policy, not from FleetLaunchAgent, and never infer grants.

Quota displays select the fullest retained measured window whose reset has not
passed, retaining 75% warning / 90% critical thresholds [quota-ui]. U expiry makes
a window unknown for availability/admission, not erased from warning display.
Keep last-known percent and original `measuredAt` under existing bounded usage
history, even after a newer refresh failure; never restamp it as a new success.
Preserve the age label (stale after one hour), including cached/transcript readings
older than five minutes. Reset-lapsed windows show Reset, never a figure or zero.
Missing/partial/expired observations cannot prove quota available; session `usage`
cannot reconstruct allowance. Retire usage subscriptions only after this parity.

Q exists without a session row: publish committed starting/refusal/failure/uncertain
outcomes, then correlate late registration to the same scoped request and activation.
Preserve aliases across recovery, never join by name or aggregate counts. Restart
turns interrupted starting into unconfirmed; missing, expired, capacity-lost or
unreadable status is unknown, not failed/never-started or permission to relaunch.
Keep producer journals/idempotence; retire consumer reads only after exact-request
index and retention/registration proofs exist, including sessionless requests.

## Side reads to delete from consumers

These are source-observed dependencies, not claims about which optional tools
are deployed. Each row is a migration gap. Delete the consumer read/decision path,
not producer journals, custody protection, audit retention or person-only content.

| Gap / current side read | Consumers and replacement |
|---|---|
| HA `/api/states`, `_status`, online and machine `_sessions` | Explicit HA lookup in [find-nodes][find]; launch list/options/recovery/ending in [launch]; [end-sessions][end-tool] defaults to HA, confirms ended from status and protects leads by name regex. Replace with exact-ID roster/index, `M.connectivity`, `M.launchOffer`, `launch`, `Q`, `ended`, `custody`, `roleBinding`. No automatic HA fallback. |
| HA decision/model/compactions, `_reply_payload`, activity/reply-ack sensors | [FleetMessenger][messenger], [FleetTransport][transport] retained HA paths; replace with attention/health/composer/receipt projections. HA sends are already retired by default, not an active default dependency; dual-run parity reader is test evidence, never authority. |
| `launched-sessions.txt`/pending ledger and local launch-result cache | [launch], [autoend], [status-board]; replace role/name/request/launcher/permission/delivered joins with `launch`, `Q`, `displayRole`, `completion`, `assignment`. Q replaces exact-request recovery even without session registration; aggregates cannot. Preserve durable request idempotence at producer. |
| Quality delivery/verdict file and PR-body `Builder:`/creation-time inference | [autoend]; replace with verified `completion` bound to assignment/request/activation/head. GitHub remains a producer input, not a session consumer fallback. |
| Reaper worktree `.git`, git status/stash/fetch/upstream containment | [reaper-live]; publish `git` and opaque assignment worktree binding; delete per-candidate consumer git reads. Atomic effect guards still reject changed revisions. |
| Reaper reservation files, prior-attempt journal and protection settings as private decision inputs | [reaper-live], [autoend], [reaper-service]; project `stopIntent`, `custody`, `lifecycle`, `M.protection`. Keep authoritative durable intents and authorization in the command service. |
| Per-machine KPI `snapshots/.../latest.json`, pending/live dispatcher mirrors, local policy/offer joins | [dispatcher], [placement], [board-sessions]; replace with `M.load/capacity/eligibility/pendingLaunches/recentLaunchFailures/modelWorking/launchOffer`. Existing service claims remain authoritative producers, not a new local roster. |
| Keeper session-directory enumeration and `events.jsonl` size; previous-state/fallback holder maps | [keeper]; replace with `transcriptBytes`, `lastProgressAt`, `roleBinding`, `roleId`. No local-only health or name-derived successor map. |
| `workspace.yaml` title/repository/branch and launch prompts telling workers to edit it | [workspace], [launch], [launch-lead][lead-launch]; host may explicitly ingest consented metadata as a producer, but consumers use `name/nameSource/assignment`. No scraping title as role, owner or authority; this session's title edit does not populate FleetNames. |
| Transcript/tool/reply text or file mtime used to infer progress, completion or delivery | Native Session [SS] and Keeper [keeper] expose the temptation; use structured health/completion/receipt fields. Parsing stays host-side; no consumer transcript read is allowed. No additional unobserved live script is claimed. |
| `roster-snapshot.json` plus separate KPI snapshots; name-regex role/name filters | [board-writer], [board-sessions], [status-board]; render directly from the scoped typed projection and explicit roles, not a second stale authority. |
| Per-machine session subscriptions/hello/usage/update probes and load channel | [pwa-host], [pwa-fleet], [pwa-load]; replace decision/header/list summary inputs with roster health/machine/usage fields, including M.providerState.windows and warning/reset parity. Keep separately authorized conversation/action channels; they cannot override roster facts. |
| Local delivery/event logs and native scheduler screen/journal reads by decision code | [messenger], [screens], [lane], [journal]; move screen/journal observation to background producers and expose `screenIdle`, `mainInputReady`, `delivery`, composer and exact receipts. Keep command-side atomic typing/dedupe safety, never substitute a stale roster for it. |
| Pump `node_roster` per-machine JSON role-to-node map | [pump nodes][pump-nodes]; replace with class/subject-to-seat S/C indices and current seat `roleId`/`roleBinding` exact execution, never a private map or one-holder-per-class assumption. |
| Stuck-prompt replacement `SessionRoot` local session-state input | [replacement adapter][replace]; replace with structured `wait`, health/progress, assignment and protection evidence; no local directory fallback. |
| Stall alarm name/`Since` join and configured `lead_node` | [alarm][alarm] and [recipient config][alarm-role]; replace role/name inference and fixed recipient with `roleId`/`roleBinding`, state age and `launch.leadRoleId`. |

## Consumer freshness crosswalk

This compact join of the decision, typed-field and side-read inventories delivers
[the consumer inventory slice](https://github.com/danswett/agent-bridge/issues/5558).
It specifies the target read contract, not shipped fields or completed cutovers.
The dated source baseline and "Today" column above remain historical; current
wire limits belong to [the registry protocol](../protocol/roster.md) and
[scale reconciliation](roster-scale.md), not the older sharding sketch below.
No new field, authority, freshness profile or consumer fallback is introduced here.

Each consumer reads the common rows plus its own rows. An object path includes
every declared nested member in the typed inventory, with the same owning producer
and bound unless explicitly split below. All rows retain their existing privacy
gates. `H` and `R` name the owning producer defined above, not a consumer-side read.
Freshness is per observation: **E** publish within 2 s, re-observe within 20 s,
expire at 60 s; **S** refresh within 2 s, expire at 3 s; **V** current committed
revision, backing revision re-confirmed within 60 s, immediate revocation;
**U** earliest declared/reset/auth expiry or 5 min; **T** immutable ended event,
retained 15 min. These are target bounds, not a claim that every producer meets
them. Disconnect/gaps invalidate dependent facts sooner; a heartbeat never renews
an unrelated measurement, event timestamp, receipt or completion binding.

| All five consumers: exact fields | Owning producer | Bound | Remaining non-roster source / migration gap |
|---|---|---|---|
| `V.scope`, `V.generation`, `V.revision` | R scoped view reducer | V | Connection/account fences exist; uniform public view fence remains a gap. |
| `V.complete`, `V.page` | R verified publication coverage | E | Truncation flags/page assembly; incomplete coverage is not absence. |
| `observations` | H measurements; R derived fields | Each member's profile | Per-field stamps/capability need producer-to-relay-to-reader parity; publication time alone is insufficient. |
| `machine`, `node`, `sessionId`, `activationId` | H process-bound identity; R validates | E | Native session/process discovery; missing activation proof cannot be patched from a name or workspace. |
| `machineOnline`, `stale`, `trust` | R presence/verified projection | E | Existing presence/trust channel; missing trust is not verified. |
| `state`, `since`, `secondsInState`, `errorSupport`, `error` | H activity/durable error; R derives age | E | Native activity/error records; six-state/error parity remains a prerequisite, never infer healthy idle. |

| Watcher: additional exact fields | Owning producer | Bound | Remaining non-roster source / migration gap |
|---|---|---|---|
| `name`, `nameSource`, `displayRole`, `launch`, `roleId`, `roleBinding` | H name/display-role/launch/role-ID metadata; R canonical roleBinding | V | Launch ledger, local claims/owner maps, name regex and registry-list error enrichment. |
| `model`, `lastActivityAt`, `lastReplyAt`, `attention`, `openAsks`, `wait`, `compactions`, `transcriptBytes`, `transcriptBytesUnavailable`, `contextUse` | H structured events/health counters | E | Registry/session health and Keeper transcript-size reads; no consumer transcript parsing. |
| `owner`, `pr`, `finished`, `completion`, `delivery`, `R.messageId`, `R.targetActivationId`, `R.outcome`, `R.at`, `R.reason`, `R.senderVerified` | H verified work/provider and delivery adapters; R receipt index | E summary; S delivery admission | Quality/verdict files, PR-body owner inference and delivery logs; exact activation/request/head correlation still required. |
| `assignment`, `statusRef`, `custody` | H committed work/custody adapters | V; assignment.pr.state E | Launch/status/claim files; repo-qualified assignment and opaque artifact references replace local joins. |
| `git` | H background worktree/provider observer | S | Consumer git/status/containment reads; must match assignment/completion head. |
| `ended` | H process/end observer; R tombstone retention | E live; T ended | Registry disappearance/launch claims cannot prove an execution ended. |
| `S.roleId`, `S.roleClass`, `S.state`, `S.roleBinding`, `C.roleClass`, `C.subject`, `C.roleId`, `C.state`, `C.revision`, `C.expiresAt` | R committed seat/custody authority | V | Private role-holder/subject maps; no title-derived routing or grant inheritance. |
| `S.load`, `M.sessionsByState`, `M.pendingLaunches`, `M.recentLaunchFailures`, `M.modelWorking` | R complete aggregates; H launch/delivery reducers | E | KPI snapshots and pending/live ledgers; no partial count may prove spare capacity. |
| `M.providerState`, `providerScopeKey` | H provider measurement/binding; R scope dedupe | U | Usage/provider side probes; expired allowance never qualifies work. |

| End: additional exact fields | Owning producer | Bound | Remaining non-roster source / migration gap |
|---|---|---|---|
| `displayRole`, `sessionRole`, `sessionRoleTrust`, `lifecycle`, `custody`, `M.protection` | H approved launch/custody/settings; R verifies role trust | V | Lead-name regex, launch ledger and local protection settings; unknown keeps the session. |
| `attention`, `openAsks`, `unsentLength`, `background` | H prompt/composer/unaged-work observations | E for attention/asks; S for composer/background | Native stop-safety/session reads; a trimmed background count cannot prove quiescence. |
| `owner`, `pr`, `finished`, `completion`, `stopIntent` | H verified work/completion and durable stop adapters | E | Quality/PR-body completion guesses and prior-attempt/reservation files; known none must be explicit. |
| `assignment`, `launch` | H committed work/launch provenance | V; assignment.pr.state E | Local launch/result joins; preserve request, revision and execution correlation. |
| `git` | H background worktree/provider observer | S | Per-candidate git reads; no dirty/unpublished/unknown head qualifies. |
| `ended` | H process/end observer; R tombstone retention | E live; T ended | HA status/registry disappearance cannot confirm an exact execution ended. |
| `name`, `nameSource`, `roleId`, `roleBinding`, `S.roleId`, `S.roleClass`, `S.state`, `S.roleBinding` | H name producer; R verified seat binding | V | Name/seat resolution, when requested, must resolve before the end command and cannot grant stop authority. |

| Reaper: additional exact fields | Owning producer | Bound | Remaining non-roster source / migration gap |
|---|---|---|---|
| All End rows | Same owners as End | Same per-field bounds | Native `ISessionSource`/stop-safety snapshot, settings, git and durable intent reads remain unmigrated. |
| `lastActivityAt`, `lastReplyAt`, `lastProgressAt`, `compactions`, `transcriptBytes`, `transcriptBytesUnavailable`, `contextUse`, `wait` | H structured progress/health producer | E | Session-directory/transcript-size/progress inspection; no mtime or byte-to-token inference. |
| `lastTool`, `turn` | H structured tool/turn events | S | Native activity/session observations; missing tool timing is unknown. |
| `assignment`, `launch`, `roleId`, `roleBinding` | H committed work/lead/role-ID provenance; R canonical roleBinding | V; assignment.pr.state E | Local owner/lead/fallback maps; escalate only to the exact verified lead execution. |

| Send: additional exact fields | Owning producer | Bound | Remaining non-roster source / migration gap |
|---|---|---|---|
| `attention`, `openAsks`, `permissionMode`, `lastReplyAt` | H structured session/prompt/permission events | E | Retained HA status/decision/ack paths and native session reads. |
| `screenIdle`, `mainInputReady`, `unsentLength`, `unsentHash`, `provenance`, `senderVerified` | H screen/composer producer; R preserves authenticated provenance | S | Direct console/composer inspection moves to the producer; effect-time typing guards remain deny-only. |
| `delivery`, `M.messaging` | H scheduler/journal and effective settings | E summary; S admission; V settings | Scheduler/local logs and messaging settings; a summary never proves an arbitrary message outcome. |
| `R.messageId`, `R.targetActivationId`, `R.outcome`, `R.at`, `R.reason`, `R.senderVerified` | H committed journal; R exact-ID index | E | Journal/HA reply-ack joins; unconfirmed never permits blind resend. |
| `name`, `nameSource`, `displayRole`, `roleId`, `roleBinding`, `predecessor`, `successor`, `S.roleId`, `S.roleClass`, `S.state`, `S.roleBinding`, `C.roleClass`, `C.subject`, `C.roleId`, `C.state`, `C.revision`, `C.expiresAt` | H metadata; R canonical continuation/seat/custody | V | Name/role maps and pump `node_roster`; prospective routing only, descriptive discovery is not holder selection. |
| `S.load` | R complete custody index plus H delivery summary | E | Private load/holder maps; incomplete or unauthorized comparisons HOLD. |
| `M.connectivity` | R transport presence plus H heartbeat | E | Per-machine status probes; offline/stale never qualifies delivery. |
| `ended` | H end observer; R tombstone retention | E live; T ended | Missing discovery cannot exclude a holder as ended; routing needs the exact unexpired tombstone. |

| App: additional exact fields | Owning producer | Bound | Remaining non-roster source / migration gap |
|---|---|---|---|
| `name`, `nameSource`, `displayRole`, `roleId`, `roleBinding` | H metadata; R verified binding | V | Workspace/title/role joins; display labels confer no authority. |
| `agentKind`, `model`, `effort`, `contextTier`, `contextUse`, `lastActivityAt`, `lastReplyAt`, `attention`, `openAsks`, `wait`, `compactions`, `transcriptBytes`, `transcriptBytesUnavailable`, `delivery` | H session/health/delivery producers | E summary; S delivery admission | Per-machine session subscriptions supply today's summaries; migrate only after projection parity. |
| `ended` | H end observer; R retention | E live; T ended | Local removal/offline cache is not an end reason or tombstone. |
| `M.name`, `M.role`, `M.hostVersion`, `M.capacity` | H approved metadata/settings; R account-bound name | V | Per-machine hello/settings/KPI joins; version/name preserve existing disclosure gates. |
| `M.connectivity`, `M.complete`, `M.discoveryHeld`, `M.sessionsByState`, `M.runner`, `M.update` | H discovery/runner/updater; R presence/coverage | E | Presence/hello/session/update subscriptions and probes; incomplete fleet stays visibly unknown. |
| `M.load` | H sampler | L: sample within 10 s; expire at 30 s | Separate load channel/KPI snapshots; retain measurement time. |
| `usage`, `providerScopeKey`, `M.providerState`, `M.providerState.windows` | H metering/provider adapters; R scope/window dedupe | U | Usage subscriptions/probes; retain stale warning history/age/reset parity, never turn expiry into zero usage. |

End/Reaper command receipts and grant/request parameters are command inputs and
outputs, not extra roster facts; [the native CLI](../../src/AgentBridge.Host/FleetEndCommands.cs)
validates them separately. Likewise, send text, conversation/approval bodies,
sign-in/diagnostic content and authorized action channels stay outside this inventory.
Producers may keep the named authoritative sources; only the consumer-side fact
joins are to be removed. Every action additionally needs its listed decision inputs,
not merely the fields used to render a card.

For current native evidence, see [Reaper intake](../../src/AgentBridge.Host/Reaping/SessionReaperNativeEvidence.cs),
[Reaper policy](../../src/AgentBridge.Host/Reaping/SessionReaperPolicy.cs),
[send resolution](../../src/AgentBridge.Host/SendCommands.cs), and the
[app session](../../pwa/js/host-session.js) / [machine summaries](../../pwa/js/fleet.js).
[The consumer boundary](roster-consumer-boundary.md) owns cutover/failing-read proof.
These host producers and relay/account projections have no designated machine;
node loss makes dependent observations offline/stale/unknown, never completed or
relocated. Durable source authority remains in its approved store as described below.

## Publication, indexing, durability and performance

Producers run on each owning host; verified reducers may run on any eligible
node with durable fenced claims. Durable names, assignments, seats, subject custody, role bindings and
checkpoints live in the protected account/project service, not a designated VM.
Node loss marks rows offline/stale, retains short ended history when known, and
never invents completion, a holder or relocated delivery. Another eligible reducer
resumes from durable revisions; unavailable authority means HOLD.

Extend `registryStreamV1`, with subscribe-before-baseline, contiguous revisions,
immutable scoped snapshots and background resync on gaps. No per-query registry
GET or disk/provider I/O. Negotiate schema/sharding capability relay-first; legacy
peers remain explicitly incomplete/unsupported, never silently "complete".
Stream generation, signed-roster trust generation and role-holder epoch remain distinct.
Keep 16 KiB signed-record/24 KiB frame/60,000-byte reply budgets; split rows and
field groups across revision-bound shards if needed. No fixed total-session cap,
no 64-row truncation, no whole-machine-only reply packing. Publish manifests with
page identity, revision and coverage; do not mix old/new pages into fake completeness.
Do not silently remove required fields to fit the anchor's proposed 1 KiB budget.

Maintain exact `(scope,machine,sessionId,activationId)`, node, authorized name,
seat-role-ID and receipt-ID indices plus complete role/model/state aggregates at update
time, plus `(scope,callerScopeKey,machine,requestId)` and verified Q alias indices independent of session indices. Colliding/ambiguous keys HOLD; an incomplete unrelated machine cannot veto
a uniquely proven target elsewhere. A negative/ambiguous result requires complete
coverage for that key; do not claim a unique name from an incomplete name index.
Maintain `(scope,roleClass)->S.roleId` membership, `(scope,S.roleId)->binding`,
`(scope,C.roleClass,C.subject)->C.roleId` custody and per-class ordered load indices
at update time, with exact-key/class coverage and observations. Multiple seats in
one class are normal, not a duplicate-holder conflict; uniqueness is per seat.
Class/subject lookup uses the custody index before the load order, without scans.
Publish membership, custody, binding and load changes in a coherent view revision.
Role lookup and send recheck custody revision and binding epoch/revocation/activation at completion.
Pages preserve snapshot/content/project/usage/credential fences; revocation and
account change invalidate projections/cursors immediately. Ended sessions leave
live indices promptly, retaining only T tombstones; idle rows remain discoverable.

Native `fleet.list` cut 10a bounds each page by both 60,000 response bytes and
256 session rows. The first request may use `page: {"size": N}` for an integer
from 1 through 256; omission uses 256. Machine groups split when either bound
requires it; this is not a fleet/session publication cap. Continuations send
only `page: {"cursor": "<next>"}`: supplying `size` again is refused. The existing
15-second connection/credential-bound snapshot fixes row membership, ordering
and content projection, so insertions/removals between pages neither skip nor
repeat rows; a new first request sees the new roster. Byte limits can yield fewer
than the requested rows. Existing account, freshness and revocation fences remain.
Lossless publisher sharding is a separate cut. Aggregate caching (#5704): a
machine's `sessionsByState` is cached per published machine snapshot and kept
until the roster republishes it or the clock crosses the next observation edge
(observed, expiry or freshness window), so a call between changes rescans nothing.

The current name-index cut keeps host-local reverse keys with committed name writes,
and probes only matching session IDs for liveness. Saved labels remain available
for same-session resume but a removed session is not a live match. Immutable roster
collections reuse their name index; replacement collections rebuild it, and mutable
custom collections are never cached. Native list-page assembly indexes names as rows
are accepted, preserving duplicate candidates and existing completeness/content gates.
This removes subsequent name scans, not the legacy CLI's full list-page read; it
does not add name-based send authority or implement cut 12b's delivery re-fence.

Latest [18:46 PT requirement][single-authority] is stricter than the issue body's
initial <1-second list target: **p95 <300 ms is a failing acceptance gate** for
indexed lookup, aggregate, each <=60,000-byte page, and full `Get-FleetList`
enumeration at both 1,500 and 5,000 sessions, not merely a reported metric.
Measure end-to-end assembly/serialization/content gates as well as local lookup;
report cold baseline/resync separately. Missing/truncated rows, any >budget page,
or an unrelated incomplete-machine lookup refusal fails regardless of latency.
Full enumeration necessarily costs O(returned bytes); bounded pages and indices
are the scalable API, not an unmeasured constant-time promise at infinity.
No benchmark or load experiment runs on a live bridge host or fleet VM; use an
offline fixture/unit harness on disposable Azure test VMs, with no test sessions.

## Ordered gap-closing slices

Each row is a separately reviewable planned cut, **at most 360 WHOLE changed lines**
(production + tests + docs), strictly under 400. These are size ceilings, not
measured diffs or implementation admission. Split an oversized cut before coding.
Coordinate existing [anchor implementation owners][anchor]; do not create a
parallel engine or claim the rest of the epic is delivered by this document.
Rows 1, 3-6, 10 and 14a follow the [enrichment decisions](roster-enrichment-decisions.md), ruled by the owner on Dec 11 2026.

| Order | Bounded cut (dependencies) | Required proof / deleted gap |
|---|---|---|
| 1 | Schema/observations and versioned privacy projection (this contract accepted) | Per-field stamps, unknown/gated semantics; migrate owner/PR/machine-name C/P gates without breaking legacy readers. |
| 2 | [View/shard/manifest protocol vectors](../protocol/roster-views.md) (1) | V.scope/generation/revision/complete/page, oversized groups split losslessly; arbitrary page count. |
| 3 | Relay shard admission/store (2) | Strict allow-list, signed ordering, cross-account isolation and rejection tests. |
| 4 | Relay stream page deltas/resync (3) | Contiguous same-revision coverage, gap/disconnect/reconnect vectors. |
| 5 | Host lossless shard publisher (3) | Remove Take(64)/drop-to-fit; ended removal; idle never evicted by cap. |
| 6 | Host immutable page assembler (4-5) | No mixed revisions; per-machine/page completeness, scope/revocation fences. |
| 7 | Execution identity/version/timestamp projection (1,5) | machine/node/sessionId/activationId, agentKind/cliVersion/hostVersion/startedAt; state/since/secondsInState and online/stale/trust preserved. |
| 8 | Ended tombstone projection (6-7) | T retention/reason, exact activation, live index removal; restart cannot resurrect an ended holder. |
| 9 | Indexed execution/node find (6-8) | One incomplete/unavailable machine cannot block another proven target; collision tests. |
| 10 | Bounded list pages and aggregate cache (6-8) | Split a large single machine; Get-FleetList pages preserve projection; M.sessionsByState from complete discovery. |
| 11 | Friendly name/source producer (1,5,7) | Explicit capture/person override, no workspace/title routing; anchor R3a and durable R3b prerequisites. |
| 12 | Name index and send re-fence (9,11) | Authorized names, duplicate/incomplete key HOLD; zero full scans. |
| 13 | Health counters/model/context projection (1,5,7) | 13a: compactions/transcriptBytes/unavailable, model/effort/contextTier and a measured contextUse reach fleet list JSON; contextUse still G (no structured measurement producer), observation envelopes pending; no byte-to-token inference. |
| 14 | Activity/tool/turn/wait/error producer (13) | lastActivityAt/lastReplyAt/lastProgressAt, attention/openAsks/error/lastTool/turn/wait; original event times. |
| 14a | Host closed-state/durable-error rollout (1,5,7,14; schema/relay capability admission) | Implement errorSupport, six-state normalization, bounded kind/category/code and activation-keyed persistence; prove error overrides working/idle/ending, restart/replay retains error/since, explicit recovery fences old replay, expiry preserves error but yields unknown, new activation isolation and legacy/unknown fail-closed mapping. Update state aggregates coherently; no Reaper, Chief/watcher or messaging state cutover before these proofs. This docs-only amendment implements none of it. |
| 15 | Background/permission producer (7,14) | background unaged counts and permissionMode, 3-second safety expiry. |
| 16 | Lifecycle/custody/stop-intent projection (1,5,7) | lifecycle/custody/stopIntent, explicit protected/unknown; durable intent source required, no new stop authorization. |
| 17 | Work claim/assignment/status reference (1,5,7; durable CAS prerequisite) | owner/pr/finished and assignment/statusRef, repo-qualified head/worktree IDs; anchor R4. |
| 18 | Git safety producer (16-17) | git summary exact activation/head; bind containment to git.head equal to assignment/completion head, dirty/unpublished/unknown HOLD, no consumer git reads. |
| 19 | Completion/verdict adapter (16-17) | completion from Quality/provider evidence matching execution/request/assignment revision/repository/PR/head and builder git.head; reassignment, new activation/request/head or missing proof makes completion unknown until reverified; no PR-body heuristic. |
| 20 | Launch/display-role/lineage and request-status projection (7,11,17) | launch/displayRole/sessionRole/sessionRoleTrust/predecessor/successor plus Q, with caller-scoped exact-request/alias index independent of sessions; prove sessionless outcomes, late registration, restart uncertainty and 15-minute retention. Canonical continuation prerequisite for lineage, no autonomous succession. |
| 21 | Adopted seat/class/custody binding verification (6,17,20; canonical adoption/custody prerequisites) | S.roleId/roleClass/state/roleBinding, C subject-to-seat mapping/state/revision/expiry and session roleId/roleBinding agreement; per-seat uniqueness/expiry/revocation/epoch/conflict/old-stop and authorized release/retention proofs, several seats per class; anchor R9, no new authority. |
| 22 | Screen/composer/sender proof producer (1,5,14-15) | screenIdle/mainInputReady and unsentLength/unsentHash/provenance/senderVerified, original observation time and S expiry; pin LaneScreens parity for working, shell/vim-normal, draft, narrow/ambiguous/missing box and unknown. |
| 23 | Lane/receipt summary producer (7,22) | delivery and M.messaging, queue/oldest/last outcome/certainty/retry summary; anchor R5. |
| 24 | Indexed class/subject/seat routing and successor fence (8-9,21,23) | Produce S.load from complete authorized custody/delivery inputs; exact seat, class membership, subject custody and ordered-load indices. Prove custody-first, released/no-match fallback, load tie-breaks, unknown/stale/gated/partial/conflicting HOLD, known-ineligible exclusion, release/count parity and successor seat continuity; no holder-authority/grant expansion. |
| 25 | Exact-ID receipt index (9,23) | All R fields, activation-bound retention; latest receipt cannot prove another delivery. |
| 26 | Machine identity/protection/eligibility (1,5) | M.name/hostVersion/role/protection/eligibility/connectivity/clockSkewMs/complete/discoveryHeld; anchor R6. |
| 27 | Machine sampled load/capacity producer (26) | M.load/capacity incl disk and sampling time; unknown never headroom. |
| 28 | Machine runner/update adapters (26) | M.runner/update from structured producers, not per-query channels. |
| 29 | Session usage attribution (7,17; native metering/durable checkpoint prerequisites) | usage session totals/coverage, event dedupe; anchor R7, no fabricated spend. |
| 30 | Provider quota/auth binding (26,29) | providerScopeKey and M.providerState including windows; scope/window-key dedupe, percent-only multi-window/reset/75%-90% warning parity, expiry/unknown admission gates; retain last-known warnings/age after five minutes, one hour and refresh failure for cache/transcript sources. |
| 31 | Machine launch-offer producer (7,26,30) | M.launchOffer with launchRequest, exact agent/model/effort/context/workspace/provider binding and effective permission modes; bounded lossless page unions. |
| 32 | Launch reservations/model counts (10,13,20,26) | M.pendingLaunches/recentLaunchFailures/modelWorking; count unregistered requests without ledger reads. |
| 33 | Native Reaper roster adapter (8,10,14-16,14a,18-21,24,26) | Delete source.Refresh/session/settings side decisions; preserve thresholds/reserve/keep-by-default. |
| 34 | Fleet Reaper adapter (33) | Delete consumer worktree git/reservation-file fact reads; durable effect journal remains. |
| 35 | AutoEnd adapter (19-20,24,33-34) | Delete launch/Quality-file/PR-body joins and local prior-attempt decision reads. |
| 36 | Placement adapter (13,26-32) | Delete KPI/pending/live/offer side joins; full-coverage headroom/reservation tests. |
| 37 | Fleet messenger adapter (12,14a,15,22-26) | Delete retained HA/log decision paths; receipt correlation and existing atomic safety unchanged. |
| 38 | Native lane decision adapter (14a,15,22-23,25) | Delete direct screen/session/journal fact reads only after screenIdle/mainInputReady parity; queueable requires idle true, authorized urgent permits known false, both require ready true; unknown refuses. Producers and atomic typing/dedupe guards remain. |
| 39 | Find-nodes and pump role-map adapter (9,12,24) | Delete explicit HA discovery and node_roster file only after class/subject custody-first, least-loaded fallback and exact-seat resolution parity; both resolve the verified current execution. |
| 40 | Launch-remote recovery/options adapter (20,26,29-32) | Delete HA/ledger/cache fact joins only after Q exact-request/alias, caller isolation, nullable-session, late-registration, restart and retention proofs; launch provenance/aggregates alone are insufficient. Prove model/effort/context option parity before offers become roster-only. |
| 41 | End-sessions adapter (8,16,24,33) | Delete HA confirmation and lead-name regex, use exact activation/end tombstone/protection. |
| 42 | Chief/status-board adapter (10,14,14a,17,19-21,24-25,30,32) | Delete regex roles, launch/Quality-file identity joins; exact owner/head and class/subject-to-seat routing, several concurrent leads per class. |
| 43 | Keeper adapter (13-14,20-21,24) | Delete local transcript-size/state/fallback maps; role binding and health only. |
| 44 | Stall alarm adapter (14,20-21,24) | Delete name/Since join and configured lead_node; role-addressed escalation. |
| 45 | Stuck-prompt replacement adapter (14-16,20-21,24) | Delete SessionRoot/local progress decision reads; structured safe replacement evidence. |
| 46 | Dashboard adapter (10-14,26-30,42) | Delete snapshot/KPI authority; show unknown/stale; include launch-lead workspace-title handoff retirement. |
| 47 | PWA session summary adapter (10-15,20-25,29-30) | Delete per-machine session summary authority only with allowance-window/warning/reset/stale-history parity from 30; conversation/actions retain separate authorization. |
| 48 | PWA machine summary adapter (26-32,47) | Delete hello/usage/update/load summary probes only after per-scope allowance-window and warning/reset/stale-history parity, including percent-only/cache/transcript providers. |
| 49 | Windows/native summary adapter (10-15,20-32) | Same projection and gates as PWA, no per-machine decision fallback. |
| 50 | Side-read architecture boundary tests (33-49) | Each adapter supplies forbidden-access tests; central dependency check permits only typed roster facts + commands, not HA/files/transcript/provider/session-source fact access. |
| 51 | Offline scale/correctness harness (9-10,12,24-25,50) | 1,500/5,000, large machine/incomplete neighbor, indexed keys, multi-seat custody/load routing and successor churn, gated worst-case rows; missing/truncated/blocked results or p95 failures fail. No live load tests. |

## Source references

[epic]: https://github.com/danswett/agent-bridge/issues/5040
[anchor]: https://github.com/danswett/agent-bridge/pull/4979
[routing-decision]: https://github.com/danswett/agent-bridge/pull/4979#issuecomment-7333095632
[seat-decision]: https://github.com/danswett/agent-bridge/issues/5040#issuecomment-7336112144
[single-authority]: https://github.com/danswett/agent-bridge/issues/5040#issuecomment-7333195312
[error-decision]: https://github.com/danswett/agent-bridge/issues/5040#issuecomment-7431978088
[FL]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host/Fleet/FleetList.cs#L13-L413
[launch-offers]: https://github.com/danswett/agent-bridge/blob/8d20ed87366ba287a9d0c1be1c6b1e268e250cac/src/AgentBridge.Protocol/FleetLaunchOffers.cs#L6-L7
[SE]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Protocol/SessionEvidence.cs#L7-L84
[SS]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Protocol/Sessions.cs#L300-L542
[FP]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host/Fleet/FleetPublisher.cs#L27-L129
[RF]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Relay/RosterFields.cs#L16-L103
[pages]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host/Fleet/FleetList.Pages.cs#L10-L73
[role]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Roster/RoleClaim.cs#L6-L42
[reaper]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host/Reaping/SessionReaperPolicy.cs#L6-L92
[reaper-host]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host/Reaping/SessionReaperHost.cs#L5-L23
[reaper-service]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host/Reaping/SessionReaperService.cs#L63-L78
[load]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host.Core/Load/FleetLoadRecord.cs#L5-L30
[native-placement]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host.Core/Load/FleetPlacement.cs#L3-L58
[usage]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Protocol/Usage.cs#L12-L58
[workspace]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host.Core/Parsing/Workspace.cs#L3-L36
[screens]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host/Lite/LaneScreens.cs#L8-L65
[input-box]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host.Delivery/Copilot/CopilotInputBox.cs#L47-L134
[launch-status]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host.Delivery/Launch/LaunchStatusLedger.cs#L6-L91
[launch-status-read]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host/SessionService.cs#L60-L75
[claude-windows]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host.Core/Usage/ClaudeUsage.cs#L506-L535
[quota-ui]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/pwa/js/usage.js#L75-L257
[lane]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host/DeliveryLaneScheduler.cs#L15-L110
[journal]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/src/AgentBridge.Host/DeliveryJournal.cs#L79-L105
[pwa-host]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/pwa/js/host-session.js#L1-L28
[pwa-fleet]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/pwa/js/fleet.js#L1-L25
[pwa-load]: https://github.com/danswett/agent-bridge/blob/e84e72f1d2305637d3c075e9d927061f61ceeb7a/pwa/js/load-feed.js#L100-L126
[find]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/tools/find-nodes.ps1#L106-L157
[launch]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/tools/launch-remote.ps1#L23-L87
[messenger]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/messenger/FleetMessenger.psm1#L115-L178
[transport]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/messenger/FleetTransport.ps1#L7-L56
[reaper-live]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/tools/reaper/SessionReaperLive.psm1#L4-L117
[autoend]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/tools/Invoke-AutoEnd.ps1#L58-L166
[placement]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/dispatcher/FleetPlacement.psm1#L7-L104
[dispatcher]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/dispatcher/Invoke-DispatcherCycle.ps1#L254-L331
[keeper]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/keeper/KeeperRegistry.psm1#L15-L82
[board-writer]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/dashboard/write_roster_snapshot.ps1#L48-L73
[board-sessions]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/dashboard/board/sessions.py#L22-L80
[status-board]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/tools/status_board.py#L22-L78
[end-tool]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/tools/end-sessions.ps1#L11-L85
[pump-nodes]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/pump/fleet_pump/nodes.py#L1-L40
[replace]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/dispatcher/StuckPromptReplace.psm1#L24-L56
[alarm]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/alarm/stall_alarm.py#L273-L296
[alarm-role]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/alarm/stall_alarm.py#L140-L150
[lead-launch]: https://github.com/danswett/slipgates-fleet/blob/375fdb644e10cbe9ee745f1bdba43900502c12e7/tools/launch-lead.ps1#L44-L51
[d4]: roster-enrichment-decisions.md#decision-4-state-vocabulary
