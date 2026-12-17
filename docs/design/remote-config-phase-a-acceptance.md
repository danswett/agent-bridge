# No-RDP Phase A: laneDelivery acceptance matrix

**Acceptance NOT RUN. Design/review only; not runtime readiness or activation authority.**
Part of https://github.com/danswett/agent-bridge/issues/4931, under the existing
[No-RDP gap](https://github.com/danswett/agent-bridge/issues/4834) and
[product-only beta exit criterion](https://github.com/danswett/agent-bridge/issues/4859).

## Scope and evidence baseline

Only a person-confirmed, device-signed, machine-targeted change to
`agentMessaging.laneDelivery`, protected history, and change-bound one-step undo.
No new key/action authority is proposed. The separate
[person-confirmed policy editor](https://github.com/danswett/agent-bridge/issues/4915)
does not add `agents.*` or general remote configuration to this allowlist.
See the [reserved protocol](../protocol/v1-sessions.md#remote-lane-delivery-configuration-contract-only) and
[dormant journal contract](../host-config.md#remote-change-journal-foundation-not-enabled).

Source snapshot: [main at 9c06ffeb86bae71829291f2ca18ac3f2465be0f6](https://github.com/danswett/agent-bridge/commit/9c06ffeb86bae71829291f2ca18ac3f2465be0f6).
The following are implementation evidence, **not acceptance results**.
OPEN/MERGED labels describe this authoring snapshot, not a live readiness check.

| ID | Producer and evidence | Availability / limit |
|---|---|---|
| P | `RemoteConfigProtocol.ReadChange/ReadUndo`, `src/AgentBridge.Protocol/RemoteConfig.cs`; [foundation](https://github.com/danswett/agent-bridge/pull/4840) | MERGED, dormant argument parser. Parsing is not authorization. |
| J | `HostConfigJournal`, `src/AgentBridge.Host/HostConfigJournal.cs`; [foundation](https://github.com/danswett/agent-bridge/pull/4849) | MERGED, dormant private device-MACed journal/head, bounded history and before-state. The matching pair alone cannot detect rollback/deletion of both files. |
| W | `HostConfigAuditWitness`; [implementation](https://github.com/danswett/agent-bridge/pull/4850), [read snapshot](https://github.com/danswett/agent-bridge/blob/e8146ebfc5e96f90074c33f58e53fed94b751b46/src/AgentBridge.Host/HostConfigAuditWitness.cs) | OPEN, independent private MACed witness: reservation before journal writes, completion after them; detects missing/rolled-back pair or witness alone. Not hardware antirollback or protection against restoring/deleting all matching profile evidence together. |
| F | `HostConfigFile.Lock`; [writer-fence implementation](https://github.com/danswett/agent-bridge/pull/4851) | OPEN, exclusive cross-process file lease for cooperating config writers, held before read through replacement. No authority granted. |
| R | `LaneDeliveryConfig`; [implementation](https://github.com/danswett/agent-bridge/pull/4853), [read snapshot](https://github.com/danswett/agent-bridge/blob/c6ce17b19a2e698667acfb5ff28e82ebeb1fe59b/src/AgentBridge.Host/LaneDeliveryConfig.cs) | OPEN, exact-byte revision, bounded validated config, checked atomic replacement/removal, preservation of unrelated choices and distinct file/parent/leaf absence. |
| C | `HostConfigChanges`; [implementation](https://github.com/danswett/agent-bridge/pull/4856), [read snapshot](https://github.com/danswett/agent-bridge/blob/ea0ec3ec2cce965a6e28b3b7073190fda22e6368/src/AgentBridge.Host/HostConfigChanges.cs) | OPEN, lease/authorization/intent/commit/terminal coordination, recorded replay outcome and latest-change undo. Its injected authorization callback is not person authentication. |
| A | Admitted machine receiver and Windows/PWA app producers | MISSING for this Phase A product path: signed-person verification integration, current read/history producer, capability gate, confirmation and verified result/undo UI. Existing person-management protocol is a prerequisite, not this integration. |

These slices are references, not native GitHub stacks or merge prerequisites for
this document. Their landing, admitted receiver/effect/audit integration and
product controls gate future **execution**, not matrix authoring.

## Common prerequisites and observable contract

`G` in each row means an approved future two-machine run with the complete admitted
P/J/W/F/R/C/A path, approved person devices, connected signer bound to sender,
correct machine/profile, current remote-management/read-only policy, signed action
and bounded durable replay/expiry checks. A same-account connection, role, grant,
valid JSON or a parsed command is never person authority. Authentication and policy
must be checked by the receiver and rechecked immediately before the effect.
Today `G` is unmet: A is missing and W/F/R/C are unmerged.

`revision` is the receiver-produced current 64-character lowercase hex SHA-256
snapshot revision, not a client-invented version. Read it again for a new action.
Change arguments are exactly `key`, `revision`, `operation` and, for `set`, boolean
`value`; `unset` omits `value` entirely, including JSON null. Undo arguments are
exactly `change` (nonzero canonical lowercase hyphenated UUID) and fresh `revision`.
Use the signed `manage.config.change` or `manage.config.undo` action, machine-only
target, no session/question/shown target and no external `contentSha256`.
Reserved read/history operations are `manage.config.read` / `manage.config.history`;
this document does not invent their missing receiver/UI schema.

For a completed write, require protected request UUID, person-device and payload
binding, host-captured before-state/revision, witnessed `prepared` intent, and a
witnessed terminal `applied` event with resulting revision. History distinguishes
`prepared`, `applied`, `failed` and `unconfirmed`; it must never relabel intent or
submission as success. The app must correlate the verified result to the exact
request/machine and show the protected history without unrelated config/secrets.
An early refusal need not manufacture a journal event: require an explicit refusal
and unchanged config, with no claimed applied event. If an effect may have occurred
but terminal evidence is unavailable, show **unconfirmed**, never success, automatic
retry, recovery or a reassuring partial-success result.

## Acceptance scenarios (every row NOT RUN)

Producer cells name the expected boundary, not a working end-to-end feature.
P/J exist dormant; W/F/R/C exist only in the OPEN slices above; A is missing.
No unit-test count or merged foundation substitutes for these product observations.

| Scenario | Prerequisites | Person input / action | Required observable result and audit evidence | Producer / exists? |
|---|---|---|---|---|
| Read and explicit confirmation | G; verified current snapshot | Person opens laneDelivery control, reviews machine/profile, old/new setting and confirms set or unset; Cancel aborts | Verified revision and explicit/absent value shown; no write on open, Cancel or mere submission; no fabricated completion | A missing; R OPEN supplies narrow snapshot |
| Set true or false | G; current revision; before-state recorded | Confirm signed set, testing each boolean separately | Only laneDelivery changes; unrelated choices retained; exact request gets witnessed prepared/applied history and resulting revision; verified read matches explicit boolean | P/J dormant; W/F/R/C OPEN; A missing |
| Unset | G; explicit laneDelivery value; fresh revision | Confirm signed unset with no value field | Remove explicit leaf, never write JSON null; verified read distinguishes absent from false and explains effective default; witnessed applied change retains undo before-state | P/J dormant; W/F/R/C OPEN; A missing |
| One-step undo | G; latest applied ordinary change; current leaf still matches its result; fresh revision | Person selects that change UUID, reviews restoration and confirms signed undo | Restore prior boolean or leaf absence; restore absent parent/file only if safe, preserving unrelated later choices; new witnessed applied event binds UndoOf to original request; no arbitrary rollback | P/J dormant; W/F/R/C OPEN; A missing |
| Missing or invalid person signature | G except signature proof | Submit unsigned/tampered command, or agent/role identity instead of person proof | Explicit refusal before config effect; no applied history or success UI. Parser acceptance cannot replace signature verification | A missing; C OPEN requires authenticated callback |
| Wrong machine or signer binding | G except signed target/sender binding | Send command for another machine, mismatched signer/sender, or disallowed own-machine app | Explicit refusal; destination config unchanged; no applied event; never retarget/re-sign automatically | A missing; P only enforces target shape |
| Stale revision | G except current revision | Confirm using snapshot from before another saved change | Explicit conflict; preserve current bytes and history; no applied event for stale request; app requires reread and new confirmation | R/C OPEN; A missing |
| Replay / changed request | G; already recorded UUID | Redeliver identical signed request within validity, then attempt same UUID with changed person/payload/revision/action/value | No second effect: exact replay can return only its recorded outcome, clearly identified as replay; changed binding refuses. Prepared/unconfirmed stays unconfirmed, never reapplied | J dormant; C OPEN; receiver replay producer A missing |
| Expired command | G except command validity | Deliver after existing ManageCommand lifetime (at most two minutes from issuedAt) | Explicit expiry refusal, no effect or new applied claim, even with well-formed args; no automatic fresh-ID retry | Existing management rule; Phase A enforcement A missing |
| Unknown / duplicate / wrong-case args | G except exact argument shape | Add unknown field, repeat key/revision, change case, supply nonboolean set or any unset value | Explicit bad-args refusal; no config write or applied event; duplicate property never silently wins | P MERGED/dormant; A missing |
| Disallowed key/action or target shape | G except allowlisted scope | Request agents.*, trust, kill switch, grant, wildcard key, mismatched signed action, session target or external content | Explicit refusal; no broadened key/action list, effect or applied history; exact other key refuses key-not-allowed, malformed command shape bad-args | P MERGED/dormant; A missing |
| Witness/history unavailable | G except usable protected audit | Attempt change with unavailable/corrupt witness, mismatched/rolled-back journal pair, unresolved intent or full bounded history | Refuse before config effect if durable witnessed prepare cannot complete; preserve evidence, never truncate/reset/repair it to proceed; no success or bypass | J dormant; W/C OPEN; A missing |
| Terminal audit unavailable | G through durable prepare; terminal recording fails | Confirm change but lose witnessed terminal completion after possible commit | Explicit unconfirmed result/history discrepancy, never applied success inferred from changed bytes; no automatic retry or undo until independently resolved | W/C OPEN; A missing |
| Concurrent writer | G; cooperating local writer contends, or file changes after planning | Attempt same-revision changes; include a save racing checked replacement | F serializes cooperating writers; stale contender refuses, intervening save is retained. After prepare, conflict closes failed if provable, otherwise unconfirmed; never overwrite a later save or claim two successes for one baseline | F/R/C OPEN; A missing |
| Modified state before undo | G except matching current revision/leaf or latest eligible change | Undo old UUID after leaf change/new applied change; also try undo-of-undo | Explicit conflict, no restoration or applied undo event; cannot erase unrelated later choices. Fresh revision permits preserved unrelated choices only while original change remains latest applied and leaf matches | R/C OPEN; A missing |
| Lost response / reconnect | G; request may have committed | Drop product response after submission; reconnect to read verified history | Show uncertain/unconfirmed until exact-request terminal evidence is verified; never infer failure then issue a duplicate effect; unresolved prepared/unconfirmed history stays unresolved | J dormant; C OPEN recorded outcomes; A missing |
| Authority revoked before commit | G at admission, policy subsequently refuses | Confirm then withdraw current authorization before commit check | No config effect after failed recheck; prepared operation closes failed only with witnessed terminal proof, otherwise unconfirmed; no prior-confirmation bypass | C OPEN checks twice under lease; A missing |
| Capability and refusal regression | Merged P/J only, or incomplete/unadmitted W/F/R/C/A | Discover capabilities; try Phase A over local pipe/from agent; try held manage.config.get/set | No usable manage.config.laneDelivery advertisement until complete admitted receiver/effect/audit readiness; local-pipe/agent and existing held-operation refusals remain. LifecycleGuard/guard 67 unchanged | P/J dormant, insufficient; capability gate A missing |

## Boundaries and future evidence

Trust/permission prompts, kill switches (including `liteKill`), grants, credential
movement, installs, restarts and host repair remain outside this phase. Nothing
here changes LifecycleGuard/guard 67, existing local-pipe/agent refusals or the
owner-authorized key/action list. No agent may confirm on a person's behalf.
Saving laneDelivery is not evidence that a running host has reloaded it; the
future product must state effective/apply timing without inferring activation or
performing an unapproved restart.

Future execution requires separately approved **disposable Azure VMs**, two machines
and the installed product app/relay only: no RDP, WinRM, SMB, HA, Fleet checkout,
PowerShell/repair script, OneDrive runtime dependency or borrowed credentials.
This issue performs no setup, acceptance run, runtime config write or live launch.
Do not induce failures on a live/owner host.

When execution is separately admitted, record each row's actual outcome, exact
product revisions, sanitized machine/request/change correlation, expected versus
observed setting and protected audit/history evidence, with explicit NOT RUN or
unconfirmed gaps. Never collect config bodies, tokens, keys or unrelated private
settings. Document/scenario review and `git diff --check` validate this design only;
they prove neither product acceptance, authority admission nor beta completion.
