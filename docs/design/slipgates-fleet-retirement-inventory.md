# slipgates-fleet retirement inventory

Design inventory for [issue 5539][issue], within [epic 5434][epic].
Fleet source commit: [55a3babe][cut] (December 6, 2026, 18:39 PT).
This note assigns destination responsibilities, not live writers or permission
to move, delete, deploy, archive, change grants or turn anything on.
Every row below is **pending retirement evidence**; no runtime was inspected.

## Boundary and owners

The [owner's engine correction][correction] and [two-home map][homes] control:
generic session health, roster, messaging, launch/end, assignment and durable
claims belong to the installed product. PR/CI interpretation, receipt policy,
failure routing, F4 arming, F5 reruns and F7 slice/brief policy belong to the
**agent-bridge blueprint pack**, workflows plus config stampable onto other repos.
Native repo-side implementations belong in `tools/AgentBridge.Quality` where
appropriate, not in the host's session-health loop or new Fleet scripts.

Owner codes are responsibility boundaries, not session names:
**HM** messaging/roster; **HL** launch/end/grants/workspaces; **HS** durable
state/claims/session supervision/roles; **HU** usage and app presentation;
**QP** repo policy/automation/Quality; **SO** setup/operations;
**DR** durable documentation; **QA** evidence and archive reconciliation.
Existing implementation custody and all real gates remain unchanged.

Disposition meanings:
**MOVE** preserves the capability in the app/host/engine, then removes its legacy
implementation; **KEEP** preserves policy, data or evidence in the product repo
or blueprint pack, not a Fleet runtime dependency; **DELETE** removes obsolete
scaffolding only after replacement and preservation evidence. Split rows require
both destinations. Git history is retained; DELETE never means erase history.

## Content inventory by destination owner

Paths below are Fleet-relative; grouped sibling names share the first prefix.
The [tool inventory][tools] explains individual helpers; [F-lane/watcher map][map]
explains the split. Grouping is by destination responsibility, not portability.

| ID | Content at the source cut | Owner | Disposition and required destination |
|---|---|---|---|
| M1 | `messenger/`; `tools/reply-session.ps1`, `find-nodes.ps1`, `FleetSessionRoster.psm1`; `dispatcher/FleetRoster.psm1` | HM | MOVE ID-only send/find/roster and correlated outcomes to native product surfaces; DELETE wrappers after callers cut over. |
| M2 | `tools/FleetOutbox.ps1`, `drain-outbox.ps1`, `Get-OutboxStatus.ps1`, `Get-SendLog*.ps1`; `tools/handoffs/reply-session.ps1` | HM | MOVE delivery/reconciliation and app outcome views; preserve unresolved attempts and evidence before DELETE of queues, reports and forwarders. |
| L1 | `tools/launch-remote.ps1`, `FleetHostVerbs.ps1`, `FleetLifecycle.ps1`, `launch-status.ps1`, `grants-status.ps1`, `end-*.ps1`, `Invoke-AutoEnd.ps1`; `dispatcher/FleetEndRequest.psm1`, `Invoke-EndRequestShadow.ps1` | HL | MOVE native launch/end/status/grant capabilities; DELETE exchanges and label adapters only after native caller parity. |
| L2 | `tools/FleetLaunchLedger.psm1`; launch/history/claim parts of `dispatcher/` | HL + HS | MOVE durable correlated intent, history, dedupe and claims; reconcile old records before retiring local/Git-branch ledgers. |
| L3 | `tools/launch-lead.ps1`, `FleetLaunchPolicy.psm1`, `FleetSessionBrief.psm1`, `New-ReviewerPrompt.ps1`, `briefs/`, `role-settings.json` | QP + HS | KEEP repo brief/model/slice policy in the pack; MOVE generic role/admission mechanics; DELETE script generators after native consumers exist. |
| S1 | `keeper/` (F9 replacement planner) | HS | MOVE role-holder/handover/succession mechanics under accepted messaging, confirmed-stop and fenced-state contracts; keep project role text in the pack. |
| S2 | `governor/`; `tools/reaper/`, `tools/cleanup/Invoke-WorktreeReset.ps1`, `tools/census/` | HS + HU + QP | MOVE generic health/end/usage/roster mechanics; KEEP project budget/hygiene policy and audit evidence. No bulk worktree removal. |
| S3 | `alarm/`; session-health portions of the Chief watcher | HS + QP | MOVE generic session watch; KEEP PR/merge-stall, queue and repo-budget rules in the pack; DELETE duplicate timers after replacement. |
| S4 | `tools/HeadlessTask.ps1`, `Convert-ToHeadlessTasks.ps1`, `Doctor-HeadlessTasks.ps1`, `Test-HeadlessTasks.ps1` | HS + SO | MOVE host-owned job lifecycle; DELETE task wrappers only after authorized installed-task cutover and rollback proof. |
| U1 | `telemetry/` native session/usage collection; `dashboard/`; `tools/Invoke-StatusBoard.ps1`, `status_board.py` | HU + QP | MOVE usage/roster presentation to app views; KEEP GitHub KPI aggregation/provider interpretation repo-side, then DELETE redundant collectors/writers. |
| U2 | `meter/`, `counts/`, `kpi/`, `status/` | QP + DR | KEEP repo quota/KPI rules, status contracts and sanitized baseline evidence; migrate active consumers, not legacy private operational dumps. |
| P1 | `pump/` (F2); `tools/handover-updaters/` | QP + HM | KEEP provider events, cursors and wake policy in the pack; MOVE final exact-session notification to the product; DELETE script callers after parity. |
| P2 | `shepherd/` (F4) | QP | KEEP exact-head gate/arming logic repo-side. Existing authorized publishers and merge-rule gates remain; no host PR-arming loop. |
| P3 | `guardian/` (F5) | QP | KEEP main/CI interpretation and rerun-once policy repo-side. The map records rerun-once direction only; quarantine/revert activation is not implied. |
| P4 | `review/`; review readiness/family/receipt gates in `dispatcher/`; `tools/FleetReadingChecks.psm1`, `tools/receipt/`, `Resolve-ReviewerVerdictPath.ps1` | QP + HS | KEEP FULL exact-head/family/receipt policy in the pack; MOVE assignment/claims/reader execution. Preserve originals; DELETE the file-route helper only after an accepted replacement. |
| P5 | `dispatcher/` (F7; roster/end mechanics in M1/L1); `tools/f7-host-settings.ps1` | QP + HL + HS | KEEP project queue/rank/slice/brief decisions in the pack; MOVE native placement/admission/launch/end/state. DELETE interim settings glue only after person-approved native UX. |
| P6 | `reclamation/` (also called F9); `synthetic/` | QP + HL + QA | KEEP regression-generation rules/evidence beside their code. Reclamation's host/repo home is OPEN in the map; no deletion until it is resolved and preservation is proved. |
| P7 | `.github/`, `quality/`, `tests/` | QP + QA | KEEP required repo workflows/config and native regression/parity tests beside replacements; DELETE Fleet-only callers/tests only with row-specific retirement proof. |
| P8 | `schema/`, `fleets/` | QP + HS | KEEP useful approved project data/contracts in the pack. Existing blueprint S1 is inert, not an accepted native schema or authority; DELETE superseded fixtures only after mapping. |
| A1 | `apptoken/`, `scripts/token-handoff` | QP + SO | KEEP provider-specific auth boundary repo-side with separately approved identity. Do not transplant SG keys/tokens/stored login into the product or a stamped repo; retire broker callers only after replacement. |
| A2 | Other `scripts/` glue | SO + QP + QA | Assign each remaining caller to native capability or pack policy; DELETE obsolete forwarding/distribution code only after consumer and evidence reconciliation. |
| O1 | `setup/`, `ops/`, `tools/Setup-FleetVm.ps1`, `tools/setup/`, `vm-bootstrap.ps1`, `install-fleet-tools.ps1` | SO | MOVE product runtime setup to installer/app as supported; KEEP CI/infrastructure setup and operator evidence repo-side, person-authorized. DELETE obsolete provisioning recipes after cutover. |
| O2 | `tools/sync-tools.ps1`, `Get-ToolsVersionGate.ps1`; remaining compatibility/install glue | SO | DELETE last, when no runtime caller, task, brief or setup step requires a Fleet checkout or `FLEET_TOOLS`; retain version/cutover evidence. |
| E1 | `tools/audit/`, `launch-controller/`, `loadparity/`, `loadproof/`, `dualrun/`, `Test-*.ps1`; root `tests/` | QA | KEEP sanitized parity/audit results and useful negative cases with native replacements; DELETE obsolete harnesses only after applicable HA and retirement gates. |
| D1 | `docs/pipeline-rules.md`, `owner-decisions.md`, `pipeline-changes/`, `operations/`, `roles/` | DR + QP | KEEP canonical policy/provenance/procedures in the product repo/pack before archival; replace Fleet pointers, without creating a second active rule register. |
| D2 | Other `docs/`, including designs, handovers, audits and retirement checklists | DR + QA | KEEP current contracts and sanitized historical evidence with durable links; mark superseded plans historical, never promote them to authority. |
| D3 | Root `AGENTS.md`, `README.md`, `.gitignore`, `.gitattributes` | DR + QP | KEEP applicable contributor/config conventions at their new home; archive an index and replacement pointers, then DELETE obsolete runtime setup instructions. |
| E2 | Remaining `tools/` files not named above | QA + destination owner | Classify every tracked residual path before archive; no unlisted helper is presumed obsolete or silently exempted. |
| W1 | Off-repo Chief watcher jobs in the [map's watcher table][map] | QP + native owners | KEEP PR discovery/owner routing, main reruns, gate-only arming/merge, verdict carry, judgment and auto-reader policy in the pack; MOVE generic launch/end/claims/delivery to HL/HS/HM. Receipt/carry and cancelled-only rerun replacements remain OPEN; each job needs its own closure record, including private source digest/provenance. |

The top-level inventory covers every directory at the cut; tools and scripts
still need per-file closure records. This is a content inventory, not a new
line-by-line PowerShell port tracker: Bridge-side retirement remains in the
[existing PowerShell inventory][ps].

## Execution, departure and state

**Where it runs:** generic jobs ship with the product and run on eligible
enrolled hosts, not a named VM; final machine effects stay on the receiving
host. Blueprint jobs run in the repository's separately admitted automation
environment and notify exact session IDs through the product.

**When a node leaves:** reconcile outstanding effects before another eligible
node acquires fenced work. An expired claim does not prove an old launch or
stop failed. With no eligible node, expose waiting/HOLD; never replay an
uncertain effect, bypass grants, answer trust prompts or fall back to HA.

**Where state lives:** authoritative generic coordination is product-owned
behind the relay, account/project-scoped and fenced; host caches are not the
authority. Provider PR/check/receipt facts remain repo-side. Blueprint cursor/
lease/recovery storage and migration still need accepted contracts: no silent
reuse of a private Fleet state branch or OneDrive as the product store.
Unavailable or incomplete required state means HOLD, not an empty successful
read. Payload retention and auth remain their separately approved boundaries.

## Archive-ready checklist

No boxes are satisfied by this note. **Apply the row record below to every
inventory ID and every residual tracked path**, including retired code and
currently active off-repo watcher/installed-task consumers:

- [ ] Record the source path/commit (off-repo consumer path/digest), owner, KEEP/MOVE/DELETE
  decision, replacement path and merged PR URL. Resolve every OPEN/residual
  item; a grouped row never conceals an unclassified file.
- [ ] For MOVE/split, prove the native capability AND pack policy replacement,
  with focused negative/parity evidence and required independent exact-head
  reads. A merged primitive without caller cutover is not retirement.
- [ ] For KEEP, preserve the canonical artifact and required history/evidence;
  redirect all active consumers and links. Export only approved sanitized
  material from private Fleet content, never topology, keys or personal state.
- [ ] For DELETE, identify replacement or documented obsolescence; preserve
  required results, held/private/dirty work and unresolved operation records.
  Deletion is a reviewed PR, not a worktree sweep or runtime cleanup grant.
- [ ] Check source AND installed consumers: workflows, briefs, setup recipes,
  tasks, tools bindings and off-repo watcher jobs. Their authorized owners
  record cutover/removal; no recurring Fleet script or hidden fallback remains.
- [ ] Obtain person-authorized dispositions for open PRs/issues, unmerged/state
  branches, cron workflows, secrets/variables/environments, App installs,
  webhooks/rulesets and runners. Retire/rotate secrets through approved owners,
  never export values; no consumer may depend on Fleet Actions or protections.
- [ ] Reconcile each launch/claim/outbox/cursor/receipt record and pending
  outcome without replay or lost work; prove departure/update recovery.
  Accept storage, retention and authority contracts before migrating state.
- [ ] Preserve all required check/hold/main-health/receipt gates and existing
  publisher authority. A port grants no bypass, flag flip, cap increase,
  credential copy or new launch/end authority.
- [ ] Run separately authorized product-only acceptance: no Fleet checkout,
  `FLEET_TOOLS`, PowerShell control scripts or HA launch route; no recurring
  person steps. Keep [beta-exit acceptance][beta] and HA retirement sign-off
  distinct from source deletion; no tests or test sessions on live machines.
- [ ] QA reconciles all row records; destination owners accept custody; the
  Chief/Quality record remaining holds and a separately authorized archive
  decision. Retain a read-only history/index with durable successor links.

Open items inherited from the map include reclamation placement, receipt
representation and the cancelled-only PR-rerun replacement; implementation,
runtime cutover, grants/privacy acceptance and archive approval remain outside
this design slice. Existing scope stays active until its own evidence clears.

[issue]: https://github.com/danswett/agent-bridge/issues/5539
[epic]: https://github.com/danswett/agent-bridge/issues/5434
[cut]: https://github.com/danswett/slipgates-fleet/tree/55a3babe179872eafdc58d44b1963c2d6808c39e
[correction]: https://github.com/danswett/agent-bridge/issues/4887#issuecomment-7305902349
[homes]: https://github.com/danswett/slipgates-fleet/blob/55a3babe179872eafdc58d44b1963c2d6808c39e/docs/design/f-lane-engine-map.md#the-two-homes
[map]: https://github.com/danswett/slipgates-fleet/blob/55a3babe179872eafdc58d44b1963c2d6808c39e/docs/design/f-lane-engine-map.md
[tools]: https://github.com/danswett/slipgates-fleet/blob/55a3babe179872eafdc58d44b1963c2d6808c39e/docs/fleet-tools-to-host.md
[ps]: ../beta-exit-powershell-inventory.md
[beta]: beta-p0-portable-fleet.md#2-exit-acceptance-all-rows-not-a-preview
