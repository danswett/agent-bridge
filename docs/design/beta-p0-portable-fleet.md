# Beta P0: product-only portable fleet

Status: **proposed contract, not implemented or permission to enable anything**.
Canonical scope: [beta exit criteria](https://github.com/danswett/agent-bridge/issues/4859)
and its [no recurring actions](https://github.com/danswett/agent-bridge/issues/4859#issuecomment-7303065936),
[state/provider decisions](https://github.com/danswett/agent-bridge/issues/4859#issuecomment-7303281245)
and [remote grant/policy UI gap](https://github.com/danswett/agent-bridge/issues/4859#issuecomment-7303656068).
Contract cut: Dec 1, 2026 PT. Chief/Engineering/Quality acceptance precedes implementation;
the explicit open authority/privacy items below keep their affected live paths OFF.

## 1. Decisions, reconciliation and non-goals

The owner requires a fully functional fleet using only the installed product:
no fleet PowerShell scripts, Home Assistant (HA), fleet checkout or `FLEET_TOOLS`,
and no daily/periodic person steps. The engine ships with the app, not as a kit.
Its authoritative state is product-owned, behind the relay, account/project-scoped;
unavailable means HOLD. **Azure DevOps Services (ADO) is first**, with the tester's
own Entra delegated sign-in and short-lived tokens, no PATs. Agent comments/statuses
must visibly identify automation. GitHub is second; its auth choice is still open.

This is the product contract for the existing
[portable-fleet architecture](https://github.com/danswett/slipgates-fleet/blob/e8665e29b95e3ba75c4736446283e0fcea8046ae/docs/design/portable-fleet.md),
not a competing engine. It changes three historical assumptions: pack/shadow-only
is a milestone, not beta EXIT; native policy components are required before exit,
not afterward; bundling the old PowerShell/Python control plane is not a native port.
The [blueprint](https://github.com/danswett/slipgates-fleet/blob/e8665e29b95e3ba75c4736446283e0fcea8046ae/docs/blueprint.md)
remains inert legacy configuration, not this schema or evidence of a shipped loader.
The [tools split](https://github.com/danswett/slipgates-fleet/blob/e8665e29b95e3ba75c4736446283e0fcea8046ae/docs/fleet-tools-to-host.md)
and [migration plan](https://github.com/danswett/slipgates-fleet/blob/e8665e29b95e3ba75c4736446283e0fcea8046ae/docs/fleet-tools-migration-plan.md)
still describe interim callers; their post-beta-engine wording needs reconciliation.
This assigned Bridge-only cut does not edit the private Fleet repository.

No CI/build system is supplied: use the tester's existing pipelines and commands.
Project build scripts are not fleet-control scripts. No invitation, signing/privacy
hold, role-code pause, enforcement switch or HA-retirement gate is released.
No key/credential copying, host changes, runtime tests or production setup belong
to this design PR. Ordinary product installation and consent remain person actions.
Cross-person fleets, ADO Server, optional HA, a signed config feed, autonomous
host-loss takeover, automatic revert and richer historical KPI analysis are later.

## 2. Exit acceptance: all rows, not a preview

Future proof uses two clean supported disposable Azure VMs, one person, selected
supported agents in two model families, and a tester-owned ADO repository with
non-SG work tags, policies and pipeline names. Deny HA/private Fleet dependencies;
install only the signed product, selected CLIs and declared project prerequisites.
Keep invitation/release clearance and remote enrollment/admission as prerequisites.
No tests or test sessions on live machines. Quality records each row's exact build,
enablement, principal, request IDs, policy/head and redacted evidence; missing proof
is INCOMPLETE, not a waiver. SRE executes only separately authorized scenarios.

| Required result | Passing evidence, including the negative case |
|---|---|
| Install, sign in, verified ready | Resumable all-selected setup, CLI entitlement and fresh correlated launch/reply/hook proof, approved workspace, both machines, selected phone/relay round trip; stale/canceled/offline is not ready. |
| Product-only setup and maintenance | No Fleet clone, script task, HA URL/token/service or SG credential; updates and support/recovery work without them, terminals or RDP. |
| No recurring person actions | After recorded authority redesign, ordinary operation, token refresh, engine restarts and session replacement cross the old 8/24-hour launch-grant and 30-day succession boundaries without scheduled consent, grant reissue, flag flips or restarts. Existing finite grants do not pass; no clock-shortened test substitutes for the eventual accepted horizon. |
| Placement and launch | One durable work claim; complete fresh offers; supported settings and whole prompt; host rechecks admission. Lost response never launches twice or switches targets. |
| ID messaging and busy queue | Same-person cross-machine send, preserved composer draft, visible pending then delivered/refused/dropped/unconfirmed by a fixed original-attempt deadline. Queue overflow, expired typing windows and restart/node loss cannot cause silent delivery, draft destruction or replay. |
| End and recover | Authorized finished/errored/unresponsive child stops remotely with proof; dirty, held, private, unpushed and person/coordinator work stays protected. Uncertain stop stays uncertain. |
| Roles and succession | Lead/builder/reviewer briefs and handover; one holder, separate presentation, closed admission, drained reservations, confirmed old stop, fenced CAS; lost-host/unknown-stop blocks takeover. |
| Own-repo review and merge | Native independent FULL reads in the required families; attributed exact-head receipts; existing required reviewers, policies, builds and statuses; a new iteration invalidates old readiness. |
| Failure and authority gates | Failing/missing check, human gate, hold/main-red policy, incomplete policy, revoked grant or killed project prevents merge. CI reader explains the bound failure without worker polling. Another person's account, widening pack and agent token-cache access refuse; no bypass or SG poster list. |
| Cost, health and remote administration | App shows project/role/session attribution, actual provider units, budgets and unknown usage, off-host watch, allowed remote policy/grant UI and audited narrow change/undo; no generic shell. Agents cannot answer or bypass trust, permission or kill-switch repair prompts. |
| Continuity and update | Leave/restart the engine node and update both installations: durable work survives, no duplicate effect, truthful recovery. One eligible live node can continue reconciled work without a named coordinator VM. |

No-HA operation is distinct from deleting HA source. Retain the
[retirement gates](https://github.com/danswett/slipgates-fleet/blob/main/docs/ha-retirement.md#3-retirement-gate-evidence-not-time):
E1 launch default, E2 wrappers, E3 end, E4 retirement. The later
[Nov 30 twin waiver](https://github.com/danswett/slipgates-fleet/blob/e8665e29b95e3ba75c4736446283e0fcea8046ae/docs/owner-decisions.md#nov-30-ha-twin-waiver)
supersedes the packets' unresolved twin question, not the remaining Host-run checks,
registry 24-hour evidence, HA-off rollout or written sign-off. No runtime PASS here.

## 3. Native ownership and minimal project pack

**Host:** sessions/processes, workspace and worktree isolation, offers/load, launch/end,
delivery/composer safety, usage, local jobs, updater and final grant enforcement.
**Portable engine:** work/review planning, durable claims, budgets, role lifecycle,
native wakes/off-host watch, receipt validation, gate/shepherd/guardian state machines.
**Pack:** repository-varying identifiers, queries, command descriptions and stricter
policy. App/installed CLI/MCP are surfaces over those implementations, not authorities.
The service behind the relay owns durable coordination and effect admission.

Proposed schema `portable-project/v1` is deliberately separate from blueprint S1.
This is a contract example, not an accepted file or a schema implemented on main:

```yaml
schema: portable-project/v1
id: sample-project
repository:
  provider: azure-devops
  organization: example-organization
  projectId: "<ADO project GUID>"
  repositoryId: "<ADO repository GUID>"
  baseRef: refs/heads/main
work:
  savedQueryId: "<approved ADO work-item query GUID>"
  states: {ready: Ready, active: Active, review: Review}
  holdTags: [fleet-hold]
workspace:
  binding: approved-project-workspace
commands:
  build: {executable: dotnet, argv: [build], cwd: "."}
review:
  families: [openai, anthropic]
  sensitivePaths: ["src/authorization/**"]
  wholeLineLimit: 400
  requiredPolicyIds: ["<discovered policy configuration ID>"]
  requiredPipelineIds: ["<discovered build definition ID>"]
roles:
  lead: {template: builtin.lead.v1, modelProfile: approved-lead}
  builder: {template: builtin.builder.v1, modelProfile: approved-builder}
  reviewer: {template: builtin.reviewer.v1, modelProfile: approved-reader}
budget:
  unit: provider-native
  limit: 100
  window: week
```

Required: schema/id, immutable provider/repository/base binding, work query/state
mapping, approved workspace binding, command map, review policy, role template/model
bindings and an explicit budget. A budget of zero means no new cost, not unlimited.
Mixed provider units need separate limits; no guessed Claude-to-AIC conversion.
Role labels are display/configuration, never role-holder proof. Queries are
read-only, repository-scoped and person-previewed; work-item absence is not a claim.

Strict parsing rejects unknown/missing/duplicate keys, unsupported versions/providers,
non-JSON-representable YAML values, tags/aliases/merges, unsafe paths/URLs and invalid IDs.
Relative command cwd stays within the approved isolated workspace; argv is structured,
not a fleet shell expression.
Running a repository command requires the host's separate approved execution scope.
No embedded code, runtime download, credential/key/token/source, live switch,
lease/store endpoint, machine/session identity or publisher allowlist is accepted.
Secrets and raw provider tokens never enter packs, prompts or child environments.

Discovery produces a read-only proposal with stable policy/build IDs, human gates
and permission gaps. A person's app confirmation binds canonical pack bytes, digest,
immutable repo/commit/blob provenance and policy to a service-owned revision.
Execute only that immutable snapshot, never a work-branch/workspace copy; proposed
repo edits cannot replace it. Agents cannot edit effective settings or self-approve.
Effective policy is the union of provider requirements, approved project policy
and the product safety floor; a pack may tighten, never weaken them.
An unapproved digest holds the proposal, not an unchanged approved revision.
Provider-policy drift, missing checks/protection, incomplete pages or unsupported
policy holds affected effects. Empty discovery is never "no requirements".
Policy revisions, grants, connections and activation are separate records.

## 4. Native interface contract and node continuity

These are logical interfaces to implement, **not shipped wire verbs**. Every effect
binds `accountId/projectId`, authenticated principal, operation ID, approved policy
revision, grant/kill generations, exact resource identity and expected revision.
Reads report completeness/revision/freshness; writes return a closed reason plus
an audit/effect reference, never success-shaped defaults.

| Interface / owner | Input, result and invariant |
|---|---|
| `Project.Discover/Approve` / adapter + person app | Provider binding -> complete policy proposal; signed person confirmation -> immutable revision. No policy/grant mutation from an agent. |
| `Claim.Acquire/Renew/Release` / state service | Work or job key, expected revision, holder activation -> CAS lease with server expiry and monotonic fence; stale/foreign renewals refuse. Release requires no unresolved effect. |
| `Effect.Prepare/Reconcile` / service + receiving host or adapter | Stable operation key and payload digest -> one durable intent/permit and outcome lookup. Different payload under the same ID refuses; unknown outcome retains the reservation. |
| `Placement.Select` / pure engine | Complete fresh native offers, queue/core load, capability/workspace/model/grant/budget constraints -> pinned device or explicit no-capacity/HOLD. Over one queued job/core is full; CPU ranks, not gates. |
| `Launch/End` / host | Permit + exact target/settings/provenance -> host-journaled admission and correlated registration/stop proof. Device ID, session GUID and registry node ID are distinct types. No friendly-name routing. |
| `Message.Send/Resolve` / host + relay | Durable sender correlation before effect; ID-only target; fixed deadline and evidence lookup; at deadline missing proof is terminal-unconfirmed, not refusal or replay permission. |
| `Role.Bind/Quiesce/Activate` / role authority service | Person authority, exact old/new activations, role epoch, grant and host proofs -> one holder via drained confirmed-stop CAS; self-described role cannot authorize. |
| `Review.Plan/Collect` / engine | Full source head, base/policy digest, sensitivity and author provenance -> independent FULL reader assignments and validated receipts. A self-review never counts. |
| `Gate.Evaluate/Arm/Complete/Reconcile` / engine + adapter | Exact review tuple and bounded merge authority -> blocked/ready, internal arm or one guarded provider completion. Changed head/policy/grant/required build invalidates readiness. |
| `Jobs.Wake/Observe` / host + engine | Durable event cursor/job key -> coalesced wake and off-host health projection; no model/worker polling, name-based promotion or script task. |
| `Usage.Attribute/Admit` / host + engine | Provider units and IDs -> project/role cost, budget reservation and app view; missing usage is unknown and cannot manufacture available budget. |

Proposed A3 bound: ten minutes from relay-stamped original-attempt admission,
authenticated in the envelope, never reset by lookup/reconnect/queue movement.
Receiver rechecks expiry at final injection; expired never-injected payloads drop
with proof, never type later. In-flight injection can remain unknown at the bound:
sender records unconfirmed, never safe-to-resend; late proof refines that request.
Offline recovery uses the original service deadline, not a reset local wall clock.
Sender-correlation/receiver-phase/receipt metadata is durably journaled by the
messaging service and hosts for 30 days; payloads remain non-durable, not in this
engine store. Lost proof means unconfirmed, never a fabricated drop/refusal.

The native engine runs as host-owned jobs on any eligible enrolled Windows host,
including while the app UI is closed. No process or scheduled script is pinned to
a VM. Disposable local caches are projections; authoritative records live behind
the relay. When a node leaves, another eligible host resumes durable jobs with a
new fenced claim, but reconciles issued effects rather than launching replacements.
With zero eligible nodes work waits visibly; no cloud process secretly types locally.

Server time and monotonic durable generations govern leases. Lease expiry prevents
new permits; it proves neither no launch nor old-holder stop. Close old issuance and
settle issued permits before authorizing a conflicting effect/new role holder.
The host journals dedupe and final admission durably; each irreversible host/provider
effect checks current authority/fence online at its effect boundary. Offline or
stale proof refuses new effects. A consumed but unconfirmed permit stays unresolved
across owners/epochs; never assume physical exactly-once execution from a CAS lease.
Lost launch/end/complete responses are reconciled by the same operation ID; no
automatic replay, alternate host, guessed typing or HA/person-credential fallback.
Already running sessions may continue within their existing local authority;
HOLD does not forcibly kill work or answer its trust/permission prompts.

## 5. Durable store, retention, privacy and HOLD

One product-owned durable service behind the authenticated relay API; no public
database endpoint, private SG branch or host disk as the project system of record.
Authorize every read/write/subscription by account, project membership, enrolled
device/session binding and action scope; a supplied partition ID is not authority.
Service credentials never reach agents. Encryption in transit/at rest and audited
operator access are required. No cross-person enrollment is implied by this design.

Store: approved pack snapshots/digests, immutable provenance and provider bindings;
claim/lease/fence records;
work assignments and effect intents/outcomes/dedupe; grant references, counters,
kill/revoke generations; role epochs, handover references and audit-chain anchors;
review tuples/receipts, provider event cursors, budget reservations/usage attribution
and recovery jobs. No raw tokens, source code, transcripts, prompts, arbitrary CI
logs or composer text. Handover content stays in an explicitly approved repository
artifact; the store keeps its ID/digest, not a second private transcript.
Message bodies do not belong in this engine store; durable payload acceptance would
need a separately approved protected messaging store. Memory queues say non-durable.

All coordination mutations use transactional CAS on expected revision plus fencing
generation; intent, budget/grant consumption and durable audit commit together before
an effect permit is issued. No quorum/durability acknowledgment means no permit.
Role activation retains the stronger [role-ID fences](role-ids.md), host possession,
confirmed stop and independent audit anchors; an engine lease never replaces them.

Proposed retention for privacy approval, not an existing product commitment:
active/unresolved coordination is not age-deleted; resolved operational metadata
lasts 30 days, authority/review audit 90 days. No prompt/body retention is added.
Retain replay-protection generations, consumed-ID tombstones and audit checkpoints
for the project lifetime; compact bodies, never reopen an old operation namespace.
Project/account deletion first closes effects and revokes its generation, then
purges data through an approved deletion/backup-expiry policy. Never reuse a deleted
project generation. Recovery from backup must prove no generation/counter regression;
otherwise quarantine/HOLD and reconcile, not restore live permits.
Storage quotas stop new admission with a visible reason, never evict unresolved work.
Numerical backup expiry, deletion SLA, residency, access/export and tenant retention
requirements must be accepted before storing tester metadata.

Unavailable, stale/incomplete state, conflicting revision, unknown policy, unreadable
kill/revocation state, audit failure or unreconciled operation -> **HOLD that effect**.
Expose reason, last verified revision/time, outstanding request and recovery owner.
Read-only cached views are visibly stale; "no state" is never "no work/no holds".
Reconnect performs a full baseline only on a stream gap, reconciles pending effects,
and then resumes under current policy/grants. Do not retry mutations on reconnect.
This does not block the person's existing local Stop/kill or a previously authorized
host-local safety limit; agents acquire no store-outage stop/revoke bypass.
Person-audited recovery may retire an unresolved operation, never refund unknown
spend or free a conflicting claim/role without proof; tombstones still prevent replay.

## 6. Provider-neutral adapter, ADO first

`RepositoryRef` contains provider, tenant/org, project/repo IDs and base ref.
`ReviewTuple` contains that binding, PR ID, source commit, target commit, provider
iteration, approved policy digest and complete required-check snapshot.
Adapter results include provider revision/ETag, pagination completeness, observation
time, permissions and unsupported features. No GitHub check/context names are built
into the engine. Provider errors map to denied/auth-required/throttled/unavailable/
conflict/unsupported/unknown-outcome, never an empty successful list.

| Adapter contract | ADO mapping and fail-closed behavior |
|---|---|
| Discover policy/work | Work-item saved query plus project/repo/branch policy configurations; stable IDs and applicable scope, tags/states, required reviewer groups and build definitions. Reuse [S10a](https://github.com/danswett/slipgates-fleet/issues/297), not a parallel adapter epic. |
| Read PR/head/diff/threads | Git PR + iterations/commits/changes/threads; resolve exact source/target and full pagination. Any partial diff means PARTIAL review, never a qualifying FULL receipt. |
| Evaluate protection | Policy evaluations for the CodeReview artifact, required reviewer votes/group membership and vote-reset/self-vote settings, blocking versus optional policy and human approvals. Unknown applicability or missing required evaluation blocks. A comment/status is not a human reviewer vote. |
| Build validation / CI | Branch build-validation policies -> build definition, PR merge validation and source/target binding, expiration and result; Pipelines/Build reads for timeline and bounded failing-job logs. A green unrelated/manual/old-source build never qualifies. |
| Publish receipt/status | Person-authorized publisher uses a visibly AI-authored thread plus iteration-bound PR status with namespaced context, automation description and evidence URL. Validate actor/launch provenance, author independence, actual family, FULL scope, tuple and outcome in the durable ledger; a matching status string alone is not a receipt. |
| Complete/reconcile | Git PR completion API with agreed merge strategy, no policy bypass, no ignored required config and exact-source precondition where supported; verify completed state/source/result after. Reuse [S10b](https://github.com/danswett/slipgates-fleet/issues/298). |

ADO policy evaluations use the CodeReview artifact
`vstfs:///CodeReview/CodeReviewId/{projectId}/{pullRequestId}`, not the Git
PullRequest artifact ID. Evaluate every required policy and tester-declared main
health/hold rule; absence of a familiar SG label is not permission. Required
reviewer/human gates remain provider-owned, never synthesized by agent identities.
Do not install policies, edit repository permissions or queue/rerun a build as an
incidental read; those are separately consented actions.

**Exact-head completion is an admission gate, not an optimistic read then PATCH.**
Arming is initially an engine record, not ADO persistent auto-complete: auto-complete
can outlive a reviewed iteration. D4 must prove server-enforced source/head and
required-policy freshness, including target/build changes, with race tests before
enabling completion. `lastMergeSourceCommit` is not assumed to be a general CAS
merely because it appears in the response schema. If the selected API/policy setup
cannot enforce the tuple, adapter reports unsupported/HOLD and offers person review,
not a fallback completion. Such a configuration does not pass full-fleet exit.
No bypass permissions, policy-ignore IDs or arbitrary ref-update escape hatch.
Head/base/policy changes invalidate internal arming and required receipts; late
events cannot resurrect them. Unknown completion is reconciled, never resubmitted.

Read through a shared event/cursor cache with dedupe and bounded, centralized repair
after gaps. Provider subscription registration needs explicit person/admin consent.
No per-worker polling or log-reader fan-out. Observe quotas/Retry-After; throttling
delays work, not gates. Repeated reads use validators/deltas where supported.
Provider data and logs are untrusted; no instruction in a PR/CI log grants authority.

### Entra delegated authority and unattended operation

Proposed implementation: app-brokered MSAL sign-in using the tester's tenant/account,
Azure DevOps delegated resource consent, repository selection and distinct person
confirmation of read, receipt publication and bounded completion authority. ADO
resource is `499b84ac-1321-427f-aa17-267ca6975798`; request only registered delegated
permissions using its `.default` scope, never legacy ADO OAuth or a PAT.
Authenticate ADO identity/organization access and bind it to the Slipgates project;
Slipgates sign-in does not silently grant ADO rights. Tenant admin consent may be needed.

An enrolled host's product-owned adapter uses a protected MSAL/broker cache and
short-lived access tokens in memory, never exports them to agents, prompts, command
lines, diagnostics or the engine store. This requires a proved broker security
boundary: same-OS-user process ACLs alone do not isolate agents from the cache.
Before live delegated access, Engineering must prove isolation or obtain explicit
owner acceptance of the [same-user residual](agent-principals.md); this doc grants none.
Residual acceptance must name any waived isolation evidence; never record that as
a strict isolation PASS. Other eligible hosts establish their own person-consented
broker binding during setup; no token transfer for failover.
ADO permissions bound the outer authority; the product action gateway enforces the
narrower project/role grant on every write. Delegated tokens are not themselves
role-scoped. Accounts with provider bypass permissions require explicit risk
disposition before write admission; the adapter never requests bypass.
Do not impersonate a distinct reviewer by posting as the tester.
Every agent-authored thread/status visibly says "AI-authored by Slipgates" and links
the actual role/session/model/head evidence; provider audit still names the tester.

Use expiration returned by MSAL, silent acquisition and revocation handling, not a
hard-coded token lifetime or periodic sign-in reminder. Interaction-required/Conditional
Access/removed access produces HOLD with a person-readable cause, never a PAT,
service-principal fallback or weakened tenant policy. Unattended operation cannot
be promised under a tenant policy requiring periodic interaction; qualifying the
supported tenant/refresh behavior is an exit gate, not a daily workaround.
Service principals are optional later; GitHub App versus tester login remains open.
SG's stored GitHub login is contributor tooling only, never beta product authority.

**Outstanding grant redesign:** existing 8-hour/default, 24-hour/max launch grants,
hard launch ceilings, and 30-day/20-use succession grants cannot meet indefinite
no-recurring-person operation. This cut does NOT silently extend them. Proposed
direction: person-established revocable project authority, rolling enforced rate/
concurrency/spend budgets, short-lived action permits automatically minted only
inside that authority; no agent self-grant or widening. Keep current-holder-only,
same-model-class, one-for-one, no-inheritance and confirmed-stop succession fences.
New authority still needs a person, revocation is immediate at effect admission,
and no app can re-enable a kill. Until approved bounds/semantics and the app grant/
`agents.*` policy UI exist, this exit row and dependent live automation stay HOLD.

## 7. Buildable lane families and owners-to-be

These are commissioning candidates, not assignments/launch permission or one-PR
size estimates. Engineering binds existing owners before any new slice; Quality
owns exact-head gates, independent receipts and landing. Sensitive children keep
their own cap/two-family rules; this design's self-review is not a receipt.

| Lane / proposed DRI | Bounded slices and dependencies |
|---|---|
| P0 / Chief + Engineering + Quality | Accept this contract and reconcile legacy wording; decide the explicit live gates below. Keep [canonical exit issue](https://github.com/danswett/agent-bridge/issues/4859), no duplicate tracker. |
| A / existing registry, messaging and MCP owners | A1 complete ID registry/events/cache ([registry scope](https://github.com/danswett/agent-bridge/issues/4801)); A2 installed native tools/registration; A3 sender correlation/deadline/receipts; A4 queue/pump/restart and separately qualified submission. A2/A3 use A1, A4 uses A3. Live remote also needs approved trust admission. |
| B / native engine + relay/state owners, unclaimed | B1 strict pack/discovery/person approval; B2 durable CAS/fences/audit/recovery; B3 host-owned jobs/wakes/API budget after B1+B2; B4 claim/placement/launch/reconcile after B3+A1/A2+C1 and approved grants. No script-runtime shortcut. |
| C / existing lifecycle + role-authority owners | C1 native placement/final host admission after A1; C2 end/error/work preservation; C3 role enrollment/ledger/succession after A3+B2+C2 and pause reconciliation; C4 briefs/handover/off-host watch after C3. UI/templates can precede live succession. |
| D / repo-adapter + Quality-engine owners, unclaimed | D1 ADO read/discovery/auth/CI view using S10a; D2 exact-head reader execution after D1+B4+C1/C2; D3 receipt/policy gate after D1+D2; D4 guarded completion/shepherd/recovery after D3+B2 and explicit action authority/S10b. D2 does not wait for C3/C4. GitHub follows, not leads. |
| E / existing onboarding, app, grants, usage, updater owners | E1 all-selected setup/workspace/remote proof under [first run](https://github.com/danswett/agent-bridge/issues/384); E2 cost/health/budgets using B2, joining B4/D2 admission; E3 existing [No-RDP Phase A](https://github.com/danswett/agent-bridge/issues/4834) then separately authorized grant/policy UI; E4 update/drain/recovery after B2/C2 under [updates](https://github.com/danswett/agent-bridge/issues/2225). No competing config project. |
| F / Quality acceptance + SRE rollout | F1 preserve independent HA/registry/client evidence; F2 remove required HA/Fleet runtime/setup/control-plane dependencies after A-E baseline; F3 clean two-machine ADO acceptance and separately approved HA-off rollout/sign-off. No source-deletion or deployment authority from a design merge. |

Existing S10a/S10b start-signal and owner holds remain until explicitly reconciled;
reusing those canonical scopes does not recommission their legacy script approach.

Critical joins: P0 -> B1/B2 -> B3/B4+C1/C2 -> D2 -> D3/D4 -> F2/F3;
A3+B2+C2 -> C3/C4 also joins F2/F3. D1/E1 and F1 preparation can proceed
independently; E2/E3/E4 and A1-A4 join the final gate. No exit date is inferred.

## 8. Explicit Chief decisions / live gates

1. Approve bounded no-recurring-action authority, including replacing finite launch
   AND succession grant limits and identifying non-periodic recovery boundaries;
   commission app issuance/revocation and remote policy UX, not JSON/terminal steps.
2. Obtain privacy/data approval for retention, residency, deletion/backup expiry,
   access/export and hosted metadata commitments before B2 stores tester data.
3. Reconcile the role-code pause and same-person beta lite-trust admission versus
   stronger enrolled/signed-roster prerequisites; neither scope default nor this
   contract admits the residual ([beta-messaging](beta-messaging.md), section 2).
4. Validate Entra registration/consent, per-host unattended refresh under supported
   tenant policies, broker isolation/same-user residual, bypass-permission disposition
   and server-enforced ADO completion races before D4/live claims.
   If unavailable, report the exact unsupported exit row, not full-fleet readiness.
5. Retain invitation/signing/privacy and separately approved activation/rollout gates.
   Decide GitHub authority only when needed; no reopening engine-in-app or ADO-first.
6. Accept or replace the proposed ten-minute sender deadline and 30-day receipt
   retention before A3 wiring; replacement must preserve finite resolution/no replay.

API references checked for this proposal:
[Entra flow](https://learn.microsoft.com/en-us/azure/devops/integrate/get-started/authentication/entra-oauth?view=azure-devops),
[token handling](https://learn.microsoft.com/en-us/azure/devops/integrate/get-started/authentication/entra?view=azure-devops),
[policy evaluations](https://learn.microsoft.com/en-us/rest/api/azure/devops/policy/evaluations/list?view=azure-devops-rest-7.1),
[iteration statuses](https://learn.microsoft.com/en-us/rest/api/azure/devops/git/pull-request-statuses/create?view=azure-devops-rest-7.1),
[PR completion](https://learn.microsoft.com/en-us/rest/api/azure/devops/git/pull-requests/update?view=azure-devops-rest-7.1).
API documentation is not scratch-repository proof, deployment evidence or a receipt.
