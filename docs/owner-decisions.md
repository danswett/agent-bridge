# Owner decisions

Dated product decisions, Pacific time. Standing pipeline rules remain in the
[Fleet register](https://github.com/danswett/slipgates-fleet/blob/main/docs/pipeline-rules.md).

## Dec 20, 2026

**Relayed by Chief S55 (u74): three more launch checks are Phase 2.** With
`agents.restrictions` `off`, the host stops requiring an approved `launch.workspaces`
entry, the machine's `allowAll`/Agency opt-in and a current person pin for remote titles
([host-config.md](host-config.md) `agents.restrictions`). They return with `on`. The
own-account boundary and the kill switches still refuse. Not built yet.

**Relayed by Chief S55 (u74): #1003 slice C approved.** The design in
[#9064](https://github.com/danswett/agent-bridge/pull/9064) is approved; it is built as
slices C1, C2 and C3, off by default.

**Relayed by Chief S55 (u75): #55 device approval is Phase 2.**
[#55](https://github.com/danswett/agent-bridge/issues/55) keeps its phase-2 label.

**Recorded at Chief S55's request: only the person's app or a lead cancels a turn.**
`turn.cancel` cancels another session's open turn only for the person's app or a
person-launched lead session on its own live credential. A session cannot cancel its own
turn this way, and workers, scripts and the command line are refused. Built in #8108; the
contract is [inbox-contract.md](protocol/inbox-contract.md) (`turn.cancel`).

## Dec 19, 2026

**15:58 PT (relayed by Chief S55): CPU and Memory bars return to the PWA Fleet cards.**
The PWA card again draws CPU and Memory bars from each online host's own live load
feed (`load.get` and `load.subscribe`), beside the roster Health word. This overrides
the Dec 15 roster-only rule (#7658) for those figures only; they never come from the
roster or from Home Assistant. Applied in #8903.

## Dec 18, 2026

**D1 on [#8397](https://github.com/danswett/agent-bridge/issues/8397): "Yes, one layout".**
Every machine has the same update layout (versions side by side, one store, one state
record, one launcher), and there is no setting that turns it on or off: the slots
on/off setting is removed. Tracked in [#8400](https://github.com/danswett/agent-bridge/issues/8400),
not built yet. It supersedes the slot activation in
[update-coordinator.md](design/update-coordinator.md) and U10 of
[no-restart-update-architecture.md](design/no-restart-update-architecture.md).

## Dec 14, 2026

**Relayed by the Chief: a launch is never refused for the host's own bookkeeping.**
A full or unreadable store, ledger or roster the host keeps for itself is not a reason to
refuse a launch. The host makes room (oldest finished records first, each logged), or
skips a precheck it cannot make, and the launch goes ahead. Authority, trust, the kill
switch and the target's own answer still refuse. It supersedes the Nov 20 rule that a
full launch request store refuses and never evicts. Applied in #7671 (launch request
store) and the remote launch roster precheck.

## Dec 8, 2026

**21:28 PT: grants, pins, allow-lists and other restrictions are Phase 2.** Phase 1 is
everything working reliably, with only two hard limits kept: the person's own signed-in
account (never another person's machines or sessions) and the owner's kill switch. One
setting, `agents.restrictions`, off by default, turns the Phase 2 checks back on
([#6381](https://github.com/danswett/agent-bridge/issues/6381),
[#6382](https://github.com/danswett/agent-bridge/issues/6382); host-config.md
`agents.restrictions`). Design notes describing those checks as current are Phase 2.

## Dec 3, 2026

**22:45 PT (ask_user to Chief S29): native-launcher answers Q1-Q5.**
The [owner's recorded answers](https://github.com/danswett/agent-bridge/issues/5292#issuecomment-7403826121)
resolve section 8 of the
[native-launcher design](https://github.com/danswett/agent-bridge/pull/5313):

- **Q1:** after a host restart, re-queue launch records that never started,
  with a full recheck.
- **Q2:** the host stops a process it started that never showed ready or
  registered by the deadline, only when no question is pending.
- **Q3:** claimed launches ship only once the relay's atomic reservation
  lands; there is no interim single-host mode.
- **Q4:** the launch grant that started a session with `--end-when-idle`
  also authorizes ending it, as in design section 4.6.
- **Q5:** the queue deadline is 10 minutes and the per-host queue limit is
  32 launches, both settings within the existing caps.

The same record says S4, S5 and S13 are unblocked and records the owner's
99.999% reliability target for roster, messaging and launches/ends.
These are decisions and a target, not implementation, rollout, launch/end
permission or measured reliability evidence.

## Dec 2, 2026

**17:01 PT (as relayed by Chief S25): negotiated roster cap raise.**
Supersedes today's 16:21 PT "no cap raise" and 16:40 PT "sharding now"
directions. Records and registry frames get capability-negotiated caps; retain
32 queued frames and 64 sessions. Full enrichment requires advertising, with
role-only fallback to older relays, never a trimmed enriched list. Sharding is
dropped unless measured need returns (more than 64 sessions per machine). R2 owns
enrichment selection, not this budget slice. This records the decision, not deployment.
Within that intent, Chief S25's 17:2x PT ruling set the numbers: 96 KiB records,
128 KiB registry frames and a 4 MiB subscriber outbox, so the
[R1](https://github.com/danswett/agent-bridge/pull/5212) full-enrichment vector fits
all 64 rows at maximum signature width (73,417 bytes). A host uses the relay's
advertised record cap, never above its own 96 KiB, and exactly 16 KiB otherwise.
R16's 17:20 PT compatibility ruling: readers advertise their frame cap in hello; a
reader that does not gets an explicit, terminal "update needed" refusal for anything
past the legacy 65,561-byte frame, never an oversized or trimmed reply and no
reconnect loop ([negotiated caps](protocol/roster.md#negotiated-registry-caps)).

**16:01 and 16:10 PT (as relayed by Chief S25): public relay fleet stats.**
For [public fleet stats](https://github.com/danswett/agent-bridge/issues/5139),
the owner ruled at 16:01 PT that roadmap data must not depend on a worker on one
machine: the relay public aggregate stats endpoint is the source for "people at
work" by role, counts only, no names or content, CORS-readable by the roadmap
page. Cost comes later from the relay through
[roster R7](https://github.com/danswett/agent-bridge/issues/4975).
At 16:10 PT the owner ruled: ENABLE after review and deploy; the code default
stays OFF and it is flipped by configuration at rollout. EXACT counts by role:
no 0-4 suppression and no rounding to multiples of five; a 30-second cache is
fine. Exact small counts can reveal individual activity in a small fleet; the
owner accepted that residual risk on Dec 2. The
[design](design/public-fleet-stats.md#7-owner-decisions-and-remaining-choices)
records these rulings; person consent (S2) and completeness (S3) remain open
owner items. Evidence: Chief S25's relayed Dec 2 rulings in the builder
assignment; no original owner comment link supplied. This entry records the
decisions, not a deployed endpoint, completed consent/coverage or enabled rollout.

## Dec 1, 2026

**21:35 PT (as recorded on the role-permission issue): role-level fleet launch and end.**
The [owner decision](https://github.com/danswett/agent-bridge/issues/5054)
replaces per-process fleet-launch grants with standing lead-role permission.
The old workflow needed about 20 documents (four leads across five machines);
successors and restarts invalidated the process bindings. The person turns on
"Leads may launch and end builders and reviewers on fleet VMs" once in the app
or PWA; it is default-off. The person sets maximum concurrent agent-launched
sessions per receiving machine and launches per hour per caller.

Every receiving machine checks the caller's authenticated recorded launch role
(`coordinatorRole`), same-account fleet-device membership and caps. The initial
decision permits builder/reviewer targets only, with lead launch person-only.
Successors inherit permission by role, without reissued process grants. Every
launch/end is audited under the caller principal and chain and shown in the
app and roster. One app/phone switch revokes the permission fleet-wide.
Answering questions, trust decisions and permission changes remain person-only.

The [21:40 PT amendment](https://github.com/danswett/agent-bridge/issues/5054#issuecomment-7336050434)
supersedes the initial person-only lead-launch restriction for successors:
the request names an ended, unreachable or handing-over predecessor. Any
admitted lead may launch a Chief successor; the Chief or the outgoing holder
may launch other lead successors. The successor inherits role permission and
is audited with predecessor lineage. New lead classes, cap raises, permission
enable/disable, answers and trust remain person-only; the kill switch also
stops successor launches.

The [21:45 PT correction](https://github.com/danswett/agent-bridge/issues/5054#issuecomment-7336111834)
replaces "one holder per role" with role classes containing multiple stable
seats: one live holder and one pending successor per seat, not per class.
Successors name the predecessor and seat and inherit lanes, open-PR custody
and launch permission, not a process credential. Person-set ratios and
total-seat caps govern opening/closing seats; every admitted lead seat holder
is subject to per-caller/per-machine limits. Class/seat routing resolves from
the authoritative roster, not display names.

These entries record decisions, not available launch/end or succession,
enabled settings, fleet-wide revocation proof or runtime grant removal.
The [role plan](design/fleet-launch-by-role.md) owns implementation and
[grant retirement](design/fleet-grants.md#retirement-when-role-permission-is-live)
waits for tested replacement admission. Existing runtime checks remain binding.

**18:46 PT (as relayed by Chief S24): single real-time session authority.**
The [owner requirement recorded on the roster epic](https://github.com/danswett/agent-bridge/issues/5040#issuecomment-7333195312)
is that the roster be the SINGLE real-time authority on everything about every
session. Every consumer, including Reaper (health/ending), placement,
messaging/delivery, role routing and dashboards, must be able to decide from the
roster alone, with no side reads of HA, ledgers, transcripts or per-machine files.
Every roster read and lookup must be sub-second regardless of roster size.
This is the product target for the epic, not a claim that this metadata slice
delivers the full contract, consumer migration or performance requirement, nor
permission for a display claim to authorize an action.

**18:42 PT (as relayed by Chief S24): role-addressed routing also unpaused.**
This scope correction supersedes the routing pause in the 18:40 PT entry below.
Display-role metadata, canonical successor-stable role-ID/presentation binding
and role-addressed routing are unpaused under the existing verification rules.
Agents must be able to reach a role's current holder (Quality, Chief and leads)
across successors. Holder authority, grants and autonomous succession remain
paused. Routing is a later slice, not implemented by this display-metadata PR;
display names and display roles do not become routing or authorization evidence.

**18:40 PT (as relayed by Chief S24): minimal roster identity unpause.**
The [owner decision on the roster design](https://github.com/danswett/agent-bridge/pull/4979#issuecomment-7333002362)
unpaused ONLY display-role metadata and canonical successor-stable role-ID/presentation
binding, under the existing verification rules. At that time, role-ID routing,
holder authority, grants and autonomous succession remained paused; the 18:42 PT
entry above supersedes the routing pause. This first implementation slice
publishes explicit launch display metadata only; it introduces no role IDs,
successor inheritance, authority, rollout or host changes.
