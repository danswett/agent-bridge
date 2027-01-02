# Own-agents messaging (AP5-lite): runbook

A temporary mode (#728, owner decision of 14:06 PT on 2026-11-08) that lets the owner's agents on the owner's
own machines message each other host to host over the relay until the signed roster (#55) exists.
Legacy fleet messenger fallback is described below; the host does not perform it.
Since the owner's decision of Nov 19, 2026, 22:07 PT it is **on by default**
for a host signed in to the account: with neither `agentMessaging.remote` nor `agentMessaging.scope` it is `own-account` (`same-person`), and it does anything
only with a present same-account peer, by the trust rule below. A host with no signed-in account sends and receives
nothing. An explicit `"off"`, an unreadable setting or a kill keeps it off; the kill switch stays. It is removed or
folded into the roster path when that lands. It is built by slices L1 to L7 (#1349 to #1355, #1369, #1371).

Beta scope (owner decision, Nov 23, exact time not supplied; option "Same person's agents only (Recommended)", recorded in slipgates-fleet
`docs/owner-decisions.md` as: "an agent may message only agent sessions of the SAME signed-in person, on any of that person's machines;
nothing crosses people. This records the default only, not the code."). [beta-messaging.md](../design/beta-messaging.md) names this scope
and the slices that build on it. The roster, duplicate memory and audit requirements below are not satisfied by it: see its section 2.

## What it trusts, and what it does not

It trusts four things, all checked on the receiving machine: the relay's account authentication (the relay
forwards only within one account, and the channel names the peer's device id); **relay presence** (the sender
must be a host the relay lists as present on this signed-in account, on a channel its device static key
authenticates; no pin, owner decision of 2026-11-19; the sender's agent signing key arrives on that channel); **signed envelopes**
(signature, 120 second life, text bound by hash, markers that can never verify in the roster path); and the
**agent credential** (AP1), which ties a message to one agent session on the sender.

It does **not** defend against a dishonest relay or a stolen relay-account login. There is no roster, so
nothing records which device a person approved or revoked. That is why the mode is temporary and
own-agents-only.

The signed roster does not gate own-account lite messaging or its local `fleet.find`/`fleet.list` routing: a fresh present host row carries `trust: "own-account"` (not roster verification), even with no pin or an unreadable pin and with `security.roster` off or observe. This trust is for messaging only, never launches, stop or remote manage; those retain their existing authorization gates. An explicit messaging off or kill refuses this routing as `off`. The actual send still requires the same account and a channel key matching the device id.

## The plain limits

### Product send command

`agent-bridge-host send --machine <device-id> --session <session-node> --text <text>
[--request-id <id>] [--urgent --reason <text>] [--topic <word>] [--attach <path>]... [--profile <name>]` uses the caller's existing
`AGENT_BRIDGE_TOKEN` in memory to authenticate to the running host's pipe.
It never issues credentials, and retries only a `busy` refusal the host vouches typed nothing (below).
Its JSON uses the [four CLI outcomes](../host-replies.md#native-send-outcomes):
`acknowledged` (exit 0) for host `delivered`; `queued` (6) for host `pending`/`queued`;
`refused` (1) for host `refused`/`off`/`undeliverable` or a pre-send failure;
`unconfirmed` (2) for uncertain delivery or the reserved discarded result below.
Never resend `queued` or `unconfirmed`. Argument errors and `busyExhausted` also
exit 1, not the former 2 and 8. The wire and MCP keep their existing vocabulary.
A `refused`/`replay` reoffer says nothing
about whether the first attempt was delivered; exit 1 is not proof of non-delivery.
An urgent reason is required, nonblank, at most 256 characters, with no controls.
Use `--text=<text>` or `--reason=<reason>` for literal values (including leading `--`); everything after the first `=` is preserved.

**Reserved consumer behavior; no current producer established by this scope.**
The CLI recognizes the literal authenticated local-host reply outcome `discarded`
with a valid, nonempty request UUID as terminal non-delivery of an already accepted
message. It emits CLI JSON with `outcome: "unconfirmed"` and the original
validated `request`, clearing `code` to null before serialization so no private
or future reason-like code is disclosed. Exit 2 remains conservative uncertainty,
not exit 1 (refused), 0 (acknowledged) or 6 (queued); the CLI no longer exposes
`discarded` as a separate outcome. Neither this result nor absent/unknown answers
permit automatic resend, reoffer or transport fallback. Unknown outcomes and
discarded replies with malformed, missing or empty request UUIDs
fail as the generic `unconfirmed` line below.
This consumer preparation emits
or enables no new wire outcome and proves no current producer or receipt-to-send
propagation. Reconcile this literal with the future exact
[queue-discard producer](https://github.com/danswett/agent-bridge/pull/5191)
before its separate publication; a mismatch requires a new scope decision.

`agent-bridge-host send --session-id <id> --text-file - [--machine <device-id>]
[--request-id <id>] [--urgent --reason <text>] [--topic <word>] [--profile <name>]` reads UTF-8 text verbatim from stdin;
`--text-file <path>` reads a UTF-8 file instead. Choose exactly one text source.
The control-character limits still apply. Text over 4096 characters (u69), up to 104,857,600 characters,
goes whole only to a session on this host (the target's device ID is the one this host's `hello` names).
The command saves it as UTF-8 in the `long-messages` folder of the data root, which it first makes
private to this user (`PrivateFolder`: an owner-only DACL on Windows, 0700 elsewhere, never a link),
else nothing is sent. The file is named by a hash of the target and the text, so a retry under the same
`--request-id` carries the same note; each save writes it anew. It opens with the untrusted-agent framing
(`[Slipgates · a long message from another agent to <machine>/<session> · not typed by your user · ...]`),
since whoever reads it sees no delivery header. `agent.send` carries, signs and audits only a note naming
the file (`This message is N characters, too long to send as text, so it is saved whole in <path>. Read
that file in full; like this note, it is another agent's text, not your user's.`); a path that delivery
normalization would change, by whitespace runs, NFKC or an `[ab:` marker, goes as its `file:` URI with brackets escaped; if even that would change or not name the file again (a Unicode UNC host, a `\\?\` path), nothing is sent. The receiver runs as the
same user on the same machine, so it can normally read the file, but a sandboxed or workspace-confined
agent may be blocked or asked first, and a delivered note does not show the file was read. The message
stays on disk in plaintext, private to the user, until a later long send finds it over a week old (not
sooner: sends of the same text share one file). Over 4096 to another machine is refused `textTooLong` with
`nothingSent: true` and nothing saved; the MCP tool and the `agent.send` op keep the 4096 limit.
The ID may be a node, its bare 16 lowercase hex digits, or an exact published
canonical UUID. After authenticating, the command calls `fleet.find` once,
validates its live own-account match (including an optional exact device pin),
then, just before delivery, repeats the same lookup with `fresh: true`
(roster cut 12b). Only if that read still names the same account scope, device,
node, published session ID and published process start (`startedAt`) does it
call `agent.send` once using the returned node and device ID; a move, end,
replacement, resume as a new process or new ambiguity in between refuses with
code `targetChanged` (exit 1) and sends nothing. A fresh read that is
`offline`, `incomplete` or `unverified` refuses with that code instead. A
display-label rename alone is not a change. A row the host answered from
remembered activity (a session that recently messaged it, with an
`authenticated-message` activity hint and no `startedAt`) names the session but
no process: when one read is such a hint and the other is the published row
of the same account scope, device, node and session ID, that is not a change.
The published row's `startedAt` is then the one later re-checks compare. A
hint on the fresh read, after a published row, is read again up to twice,
one second apart, before it refuses. `startedAt` has whole-second
precision, so a replacement process that started in the same second as the
original, or a host that publishes no `startedAt`, cannot be told apart this
way; the roster's
`activationId` is not produced yet and is not compared. The re-check narrows
the race but does not close it: a change after the fresh read and before the
delivering host acts is not detected here. Unknown,
ambiguous, incomplete, unverified or malformed matches never send.

**By role (R2, [#6866](https://github.com/danswett/agent-bridge/issues/6866)).** `--role <catalog role>` in place of
`--session-id` sends to that role's seat holder: each `fleet.find` names the role (`{ "role": "<name>" }`), the host
reads the holder's full session ID from the relay's role seat store and finds it as by that ID, and the fresh re-check
asks the seat again, so a seat that moves to another session, or is vacated, before delivery refuses `targetChanged`
and sends nothing. A role with no holder, or a seat the host cannot read, refuses `noRoleHolder` before any send. A
role never combines with `--session-id` or `--session`. MCP `send_to_agent_session` takes `role` in place of `session_id`
the same way, and `sessions find --role <catalog role>` (or `--role-id`) shows the holder. `--role-class <class> --subject <subject>` (MCP `role_class`, `subject`) sends to the holder of the seat holding the subject's custody, else of the least-loaded open seat of that class, refusing `unavailable` when either cannot be read; it assigns nothing. `--role-id <seat ID>` (MCP `role_id`) names the
seat itself by its canonical ID (lowercase UUID v4) and works the same way through `fleet.find { "roleId": "<seat ID>" }`,
also refusing `noRoleHolder` if the answer holds any other seat; it never combines with `--role` or `--session-id`. **The seat at the relay (R2b).** The send carries the seat it was
resolved through (`agent.send` `roleId` and `epoch`, from `fleet.find`'s `seat`, with the holder's full `sessionId`; the fresh re-check also needs the same
epoch). On the relay route (`relayMessages.enabled`, a plain message to another host) the host keeps that seat beside the
sealed capsule in its outbox (its own file, so an earlier host still reads the record and puts it without the seat), and puts it on `message-put` only to a relay that offers `roleSendV1`: the relay then queues
the message only if that seat, at that epoch, is still held by the target session on the target host, and refuses
otherwise. A retry of the same request puts the seat its first attempt held, never one resolved again; the same request
named under another role, or none, is a reuse. A relay without `roleSendV1`, the direct lite route, and a busy retry carry
no seat: they rely on the re-check above. A put with no seat is byte for byte what it was.
Every invocation writes exactly one JSON line, including failures, using the
four CLI outcomes above with `code` and `request` fields. Failures before send
are `refused`; a lost or invalid send reply is `unconfirmed`. Invalid arguments
in either selector form exit 1.
Exit 3 is reserved for the fleet script's sender-side outbox, which this command
does not implement; receiver `queued`/`pending` always exits 6, never 3.
There is no HA path, fallback or automatic replay on any outcome. The only retry
(#5412) is a `refused` reply with code exactly `busy` that the host vouches
`nothingSent` for: the command resends the same text at most three more times,
30, 90 and 180 seconds apart, each carrying `sentAt` = the first attempt's Unix
seconds, and writes one stderr line per wait. A `--session-id` retry first repeats the fresh target re-check
(above) and ends with its refusal, such as `targetChanged`, sending nothing. A fourth vouched `busy` ends as `refused` code `busyExhausted`,
exit 1. Any other `busy` is `unconfirmed` (exit 2) under its own request ID and is never resent (#6036): the
receiver also reports `busy` after keys that may have been typed (#5910), and without a supplied request
ID a new `agent.send` cannot be deduplicated, so a resend could type the text twice. Today no receiver
`busy` carries `nothingSent` (that needs `KeyDisposition.NoKeysSent`, reply-deduplication.md cut 3), so a
receiver `busy` reads `unconfirmed` and is not retried. Every other outcome or code, including `rate` and
`senderRate`, is final at once; a lost or invalid retry reply is `unconfirmed`
(exit 2) and is not retried. With `--expects-reply`, any receiver refusal the host does not vouch
`nothingSent` for reads `unconfirmed` (exit 2) the same way.

The authenticated local `agent.send` pipe data also accepts optional `request`,
a nonempty lowercase UUID in D format. The sender preserves it verbatim in the signed
envelope and returned outcome, including an `off` outcome when messaging is off or
unwired and a local `senderRate` refusal; omission still generates a fresh UUID. A present
null, wrong type or malformed UUID refuses as `badRequest` before auditing or
sending. The CLI's optional `--request-id <id>` validates with that same rule and
passes the supplied string unchanged as `request`, including on a vouched-busy retry.
Omitting the flag preserves host-generated IDs. Reoffering the same ID with the
same caller, target and message uses the existing send path: a lane-enabled receiver
can answer from its recorded outcome, while a legacy or lane-off receiver can refuse
`replay`, which says nothing about the first attempt. A new ID is a new send.
This is not a read-only receipt lookup: an unseen or no-longer-retained ID can send,
so never substitute a new ID after an uncertain outcome. Request IDs leave host/wire
outcomes unchanged; CLI outcomes and exits follow the four-outcome contract above.
The CLI adds no operation, state, outcome code, automatic reoffer,
durable claim or cross-transport fallback
([scope](https://github.com/danswett/agent-bridge/issues/6086)).

The local pipe and authenticated host-to-host request carry `priority` (`normal`
by default, or `urgent`), optional `reason` and optional `topic` (#6158: `send --topic`, 1-64 of
`A-Za-z0-9._:-`; the newest queued item per sender and topic replaces the unsent one) beside the signed envelope.
These are requests, not signed authority: the receiver retains the verified
agent/script principal and the existing journal grants or demotes urgency.
Capability issuance and receiver-audience binding are described in [Urgent CLI and priority authority](#urgent-cli-and-priority-authority).
With the lane off or a legacy typing target, an upgraded receiver refuses urgent
as `urgent-unavailable`. Older hosts ignore these additive fields: urgent
behavior requires upgraded sending and receiving hosts.

### Copilot background-only wait

A Copilot turn whose footer says `Waiting for background agents` or
`Waiting for background commands` is still a running turn: it resumes on its own
when that work ends and redraws the input box, so text typed into it can be cut
off part-way and left unsent (#6307). An agent's delivery, on the lane or the
legacy path, is therefore never typed during this wait: the lane holds it,
nothing typed, and hands it off whole, once, after the turn ends; the legacy
path refuses it as `busy`. Even with a stale `idle` status, a positively empty
box with a running-turn footer reports `busy`, not `composerNotEmpty`; an
occupied or unverified box retains the legacy refusal. An idle session whose footer only shows
`esc stop agents` or `ctrl+c stop agents` (no wait label, no interrupt/edit hint)
is idle and still receives. No native Ctrl+Q is authorized.

### Urgent CLI and priority authority

`agent-bridge-host send --machine <device-id> --session <node-id> --text <text> --urgent --reason <text>` uses the caller's `AGENT_BRIDGE_TOKEN`; normal sends omit both urgent flags. The pipe's `agent.send` and authenticated host-channel request carry `priority` (`normal|urgent`) and `reason`. The receiver validates after envelope verification: channel-authenticated fields request priority, never grant it. The signed principal selects the capability; urgent reasons must be nonblank and at most 256 characters. At the receiving machine, a person runs `agent-bridge-host grants priority issue <principal> <hourly:1-3> <minutes:1-1440> [--profile <name>]` and types the displayed digest in an unredirected console; `grants priority revoke <id>` uses the same confirmation. The principal is exactly `<sender-device-id>/<sender-session-id>` (or the authenticated script principal). Both mutations use the grants person/desktop ancestry guard, refuse credentialed callers, and act on the running host's own priority journal, bound to its account, device and profile. No independent writer or launch grant is created. The journal audits issuance, revocation, requests, consumption and demotion. Limits are at most three urgent sends per rolling hour and 24 hours of capability life; existing overlapping-capability and final-dispatch checks still apply.
Option A keeps authority/quota within one host run. Priority-only audit files/heads under `priority\<run-id>` never restore authority; restart requires fresh person issuance and resets quota. Delivery history stays in its existing journal, avoiding mixed-history priority quarantine without weakening validation. With lane delivery enabled for Copilot, Claude or Codex, admitted urgent uses the fenced empty-composer Enter steer path and reaches the next tool boundary rather than turn end; it cannot answer a pending prompt. Missing, expired, exhausted or revoked authority demotes to normal and reports why. An urgent request for a non-lane target returns `urgent-unavailable`, never an idle-path success. Exit codes follow the [product send command contract](#product-send-command-partial-urgent-slice) above. This implements the urgent addition to [issue 4877](https://github.com/danswett/agent-bridge/issues/4877#issuecomment-7305076024); the grants guard prerequisite [issue 4875](https://github.com/danswett/agent-bridge/issues/4875) is not bypassed.

### Queueable relay adapter (Phase 1 wired, on for fresh installs)

The host-only `LiteDeliver` lane seam uses the existing slice-2b2b
`DeliveryLaneScheduler.Offer`/`Query` and dispatcher. Phase 1 S1-S6 are merged:
`Program` supplies the shared delivery gate to `LiteComposition`, which creates
one composition, pump and notice sink, with shutdown wiring for that host run.
`agentMessaging.laneDelivery` is **on when absent** ([#6160](https://github.com/danswett/agent-bridge/issues/6160)), so a
fresh install and an upgrade behave the same ([host-config.md](../host-config.md)); a person's explicit `false` stays off.
The lane requires messaging on (not `"off"`) and `liteKill.On`, rechecked at dispatch;
an unreadable setting leaves it off. An enabled lane whose journal cannot open
refuses the send, never falls back to legacy typing.
With the flag off, legacy Copilot delivery retains ordinary idle delivery and
the guarded background-only exception above.
Its contract follows [message-delivery](../message-delivery.md#lanes-and-key-path-slice-2):
a verified, authorized ordinary Copilot, Claude or Codex offer to a working session waits in the host's queueable lane,
without typing or holding ReplyService's claim/typing slot. The authenticated
sender, resolved target and captured launch/grant/process fence stay bound to it.
An ended ingress request does not revoke that authority; each dispatch rechecks it.

With a verified process start binding, the host flushes a DPAPI-protected payload and
its enqueue journal record before returning node-bound durable `queued`. Without
that binding it returns memory-only `pending`, never invented durability.
The Fleet messenger, `slipgates-fleet/tools/reply-session.ps1`, maps either initial acknowledgement to
**exit 6**, just as it maps `queued`: accepted, not yet delivered. Neither permits
a resend or a Home Assistant fallback. This is not Bridge's historical HA-only
`tools/agents/reply-session.ps1`, whose exit codes are different. The host waits for a positively idle
session (never during the background-only wait above) and an empty input box,
then makes one fenced, journaled batch handoff.
Batching preserves each UUID/sender and checks every member's final authority;
the UTF-8 burst budget limits a submission, never admission to the durable backlog.
Native Ctrl+Q qualification/submission remains unwired and its capabilities Unknown;
host `pending` does not mean the CLI's own queue accepted anything.
Claude and unqualified Codex normal handoffs require positive idle and strictly
empty composers, regardless of `claudeBusyQueue`; a stale Idle status whose screen
still shows an interrupt/stop footer is busy, and one under a dialog has unknown
readiness and keeps waiting. Their host-held path reserves
the journal before keys and never retries Enter. Codex's prepared native key is
Tab; exact adapter/terminal qualification still refuses it. No flag is enabled.
An enqueue-only Claude receipt is not strict after-turn delivery and settles
unconfirmed, never authorizing another handoff. The lane then watches Claude's transcript,
read-only and keyless, for the take of that prompt's own request id, and only that take records it
delivered (#6258); with no take it stays unconfirmed.
The receiver and sender preserve `pending`, `queued` and `unconfirmed` separately.
Only this lane `queued` adds the optional `durable: true` (#6809), which lets the sending host
release its sender custody; busy Claude's memory-only `queued` and older receivers omit it.
A durable `queued` acknowledgement's `code` is `accepted; typing at next safe point`
(messaging audit item 6): admission, not a stall. When a draft has held the unparked lane's input box for 2 min
(a `composerNotEmpty` verdict seen in the last 10 s), the code is `held: input box not empty` instead. Once the item is more than 30 s old,
an authenticated same-ID reoffer's acknowledgement adds `; deferred: <reason> since <UTC time>`
(`yyyy-MM-ddTHH:mm:ssZ`) when the lane knows why it waits: `busy`, `composerNotEmpty` or
`screenUnreadable` (a readiness verdict seen in the last 10 s), `lane-parked` (since the lane or a doorbell ahead of it parked;
a Submitted doorbell parks when its 10 s proof window closes, and one recovered after a restart, or pending while the mailbox did not open, counts from its ring record), or
`lane-stopped` (the host stopped lane delivery; it outranks the others). A memory-only `pending` acknowledgement gets the same suffix
after its own code. The outcome is unchanged;
mailbox-filed mail keeps its own `Mailbox: …` code, and a receipt probe still answers the state alone.
Same-ID signed reoffers query existing bound state, never enqueue again or bypass
channel, signature, body or target checks. Restarted handoffs remain unconfirmed
without new keys. Never-handed-off durable payloads recover in journal FIFO after
current account, exact process and launch/grant fences pass; missing evidence holds.
Memory-only pending payloads follow the kernel's restart drop.
The failed-stop pump limitation in [message-delivery](../message-delivery.md#lanes-and-key-path-slice-2)
still applies. S5 notices are memory-only and returned on an authenticated same-ID
reoffer/replay; they do not push an eventual receipt to the sender.
The sequence and original body remain bound to the flushed pre-key handoff API.
Both lane and legacy agent sends type the same human-readable Lite header:
`[Slipgates · from an agent on <machine> · session <session> · request <id> · not typed by your user] <text>`.
The verified principal supplies the fields, never message text. At the real key
boundary the host arms exact-prompt attribution, publishing `userMessageFrom=agent`
and its sender label for live cards and history. All clients use that provenance;
a person pasting either header form is not promoted. Pending offers leave no arm;
an unconfirmed send restores only its own still-waiting arm, never retypes.
Windows/PWA retain their provenance-based rendering; native Apple clients show a
collapsed agent disclosure instead of their former unconditional "You" section.
This attribution applies to live offers in this host run. Restart-recovered
durable offers retain the canonical journal frame without restoring a driver arm;
clients do not infer trusted agent provenance from that frame.
Leading attachment tokens use `(at)` so journal normalization cannot restore `@`.
The lane normalizes the canonical body before escaping, including supplementary
format characters that could otherwise disappear and expose an attachment token.
Known node-addressed UUIDs use the authenticated sender/recorded full-target
binding for history and body-HMAC checks even after discovery loses the target.
This never resolves a new recipient, renews authority or admits another offer.
An optional positive-revocation predicate distinguishes an identified PID/start
stamp or account change from a temporarily false current fence. Proven revocation
flushes `dropped: revoked authority` before removing the item and notifying through
the existing notice seam. After admission, busy, questions, holds and missing
dispatch evidence keep the item queued/pending. The queue store is node-bound, not
shared cross-node storage; no live probe is added.

- ID-first host selection ([#3607](https://github.com/danswett/agent-bridge/issues/3607)): `machine` is an exact present host device ID (32 hex digits; publishers use canonical lowercase and comparisons are exact). Names are display only; names, fragments and a name-reusing successor never retarget. Unknown or offline IDs refuse loudly with the ID, before signing or opening a channel; the host never retries or falls back to HA.
- Sender boundary: this cut acquires no session roster. The pipe still takes the receiver's exact session node, and the receiver retains its existing full-ID/node resolution and final-effect fences below. No role IDs or claims are introduced.
- Own machines and own agents only. A message from any other account is never accepted, whatever it carries.
- Same machine means local delivery through the same signed receiver checks (owner-approved 14:34 PT Nov 21, 2026). A target device id equal to the sending host's own id routes locally, even without relay presence for itself. The host passes the signed envelope through the same receiver, replay/rate limits and reply-target gates, bound to its own device key and current signed-in account; it never opens a remote channel to itself. Unknown other host IDs refuse loudly as `noSuchMachine`. With `laneDelivery` off a busy local Copilot target (including one in the [background-only wait](#copilot-background-only-wait)) is refused as `busy`, not `offline`; with it on, an authorized busy Copilot offer follows the host `pending` path above.
- Every host signed in to the account and present on the relay is trusted; there is no pin, and no per-device approval or
  revocation by the signed roster until the roster lands.
- Text, at most 4096 characters (a longer CLI send to this host goes as a saved file, above), with optional files (see [Attachments](#attachments-additive-no-version-change)). Delivery uses the same typing routine the Home Assistant reply path
  uses, and text goes only into an idle session (capability-authorized Copilot urgent too; a queueable send is held through the [background-only wait](#copilot-background-only-wait); a working Claude too, only with `agentMessaging.claudeBusyQueue`, proposed, off by default; see [message-delivery.md](../message-delivery.md#busy-sends-to-claude-let-claude-code-queue-part-of-2568-proposed-owner-decision-pending)) with its input box on screen (Copilot: empty; Claude: see `notReplyTarget` below, as its suggested prompt reads as words; under a labeled top rule it must be empty, else `composerNotEmpty`: [host-replies.md](../host-replies.md#claude-code-and-codex), #4791). Delivered text starts with one fixed
  prefix line naming the sending machine and session on legacy and live lane paths; restart recovery retains the canonical journal frame as noted above.
- Launched sessions in any permission mode (#6159): with messaging explicitly on (`remote: "own-account"` or `scope: "same-person"`), a session receives only if this host launched it (in `ask` or allow-all mode) and either the existing `agentMessaging.allowAllTargets` plus exact `agentMessaging.allowAllTargetSessions` list grants it, or `agentMessaging.allowAllLaunchedTargets` is on for this machine. That switch is on when absent (#5884), so with messaging explicitly on (a fresh install seeds `scope`) every live session this host launched receives with nothing set by hand; an explicit `false` or an invalid/non-boolean value is off, off and kill still refuse, and it is read afresh per message. It is independent of the unchanged list path; display names and wildcards never grant access.
- Target: the full session id or the node id `agent_bridge_<16 lowercase hex>` the roster and `fleet.find` publish (#3399). A node id is used only when exactly one live session here maps to it, discovery does not hold that session's agent (a held pass may miss a second one) and any hold stays the same during the lookup (#3933, [reply-deduplication.md](../design/reply-deduplication.md)). Otherwise it is refused, never guessed: as `sessionResolutionIncomplete` when a hold was seen (the session may be live but not listed yet: retry), else as `noSuchSession`. A full session id is not affected by a hold. Gates, the allow-all list, rate and typing all use the resolved full id; the log keeps the target as sent.
- Which sessions receive: a live launch here with the grants above. Permission mode does not decide receipt: an `ask` launch receives exactly like an allow-all one, under the same screen, draft and race guards, including at dispatch and recovery after restart. A person's draft is never sent with a message to an `ask` launch (#6176): even off the lane, an `ask` Claude target (or one whose launch mode is momentarily unknown) needs a strictly empty composer at preflight and in the typing slot, else `composerNotEmpty` with no keys, and every later chunk and the Enter are fenced on the box holding only the message typed so far. The forced-ask gate (`ForcedAskGate`, fixed reason `forcedAskUnproven`) governs only answering protected prompts, never message receipt; no production forced-ask isolation provider exists yet, and lite text never answers a prompt. On `SessionStarted`, the host atomically saves session id, permission mode, pid and exact process start time to device-key-authenticated, same-user-only `lite-launches.bin` beside `config.json`. After discovery at host startup, only entries still matching the live session's pid and process start time count; records whose saved process is verified exited or reused are pruned, also during serving. An unreadable, corrupt, tampered or oversized file loads empty (safe); a failed save grants no recorded target. Sessions started by hand never qualify, even if listed. A host restart preserves eligible launch entries, subject to current grants and every existing delivery guard.
- In-process resume: when a CLI switches session IDs without exiting, its newly discovered ID keeps the original launch's eligibility only while its verified pid and exact process start time match one unambiguous authenticated launch record. The original launch ID may still supply an exact-list grant (or the current ID may be listed); removing that grant, disabling messaging or using the kill switch still revokes delivery. The same match is required after host restart. Opening the old session ID in another process neither removes the still-live original process's launch evidence nor grants the new process eligibility; pruning requires verified exit or reuse of the recorded process. Recording a genuine replacement host launch preserves both processes' separate permission modes and the earlier launch ID, including across restart. The authenticated log retains its dictionary format; displaced records carry an optional `LaunchSession` identity, while older records use their original dictionary key. Storage keys themselves grant nothing. Missing process/start evidence, process replacement or pid reuse grants nothing; hand-started sessions without launch evidence remain `notReplyTarget`. The old session ID and its previously captured delivery fence cannot follow the resumed session.
- Rate: the receiver allows at most 6 messages a minute and 60 an hour from one sending session to one
  receiving session. The sender side allows 6 a minute per sender-receiver pair, in the messenger script (fleet #56), covering both the relay and Home Assistant routes. The native sending host also enforces 6 `agent.send` attempts a minute per authenticated caller and target device/session (#5412), counting every attempt whatever its outcome, `busy` included; the seventh is refused locally as `senderRate` (final, nothing sent, audited like any refusal). Its windows are in memory, so a host restart resets them, and past 1,024 live pairs a new pair is refused (fails closed). Beyond the receiver's cap is refused as `rate`, which is final. **The receiver's budget counts deliveries that may have typed.** A refusal that typed nothing (`busy`, `notReplyTarget`, `composerNotEmpty` and the other plain refusals that carry a code) gives back exactly the hit its own request took, so a sender that retries a `busy` target cannot lock its pair out with `rate` (#1117); `delivered`, `queued`, `pending`, `unconfirmed`, a failed delivery (keys may have gone) and a result with no code stay spent, and a replay query never counts and never refunds. Because a refused send now costs no budget, the rate cap no longer bounds refused work: only the replay table (4,096 request ids, 150 seconds) does. **In place** (slipgates-fleet #1182, merged): the sender side keeps busy retries under the same 6 a minute per pair, with retries spaced at least 10 seconds apart and `reply-session.ps1` sending nothing, before its first attempt, to a pair that already has 6 Slipgates attempts in the last minute in its send log; a `rate` refusal from the receiver already stops the call.
- The duplicate memory covers the relay route only. The relay and Home Assistant keep separate in-memory stores, so a resend over the other route could deliver the same message twice. That is why there is no Home Assistant fallback after an `unconfirmed` relay send (it is terminal and never resent); the separate stores matter only for the fallbacks that remain (offline, `undeliverable`, and one send after a clean `busy` or `notReplyTarget` refusal). A shared store comes after the cut-over.
  Outside the journal-backed lane, the duplicate memory is in memory only, so a host restart inside the 2 minute window can also deliver one message twice.
- A remote-host device ID absent from presence fails at once as `refused: noSuchMachine`, naming the ID. Nothing is signed or queued, and identity refusals hold without HA fallback.
- "Delivered" means typed and acknowledged, not read.
- **Not in the first version; each is required before anyone beyond the owner uses it:** the signed roster, durable duplicate memory, and a full audit log (today delivery outcomes and each evaluated gate's decision and reason are logged without message text).
  The owner accepted these skips. Until the roster lands, anyone with access to the owner's relay account
   could message his sessions, and any message from a present own host is typed into a session there that is idle (never a Copilot turn in the [background-only wait](#copilot-background-only-wait); a working Claude with the proposed flag on), has its input box on screen (empty for Copilot; see Claude under `notReplyTarget`), and is host-launched or allow-all (see the next limit).

### Optional `sentAt` (additive, #4435; no version change)

The relay message may carry `sentAt`: the Unix seconds when the sender FIRST asked to send, kept by a tool that retries a busy send.
It sits beside the envelope, unsigned, and a host that does not know it ignores it. A receiver uses it only to order messages from the
same authenticated sender to the same session and to print `STALE: sent HH:mm PT, ...` on an older one that arrives after a newer one;
never for authorization, expiry, dedupe or anything else. It is believed only within two minutes after and a day before the envelope's
own `issuedAt`; otherwise it is ignored and the header says `send time not given`. Absent, `issuedAt` is used and nothing changes.

### Attachments (additive; no version change)

An agent can send files with a message, as the person's own uploads go with a reply: CLI `send --attach <path>` (repeatable),
MCP `attachments`, pipe `agent.send` `attachments` (full paths). The same limits apply: at most 10 files, each 1 byte to 100 MiB,
a name of at most 255 UTF-8 bytes with no control characters.

- **Where they go.** To a headless (inbox-owned) session on this machine (slice S1) or on another machine of the account that is
  present now (slice S2). A send with files from a script credential, from a host with no attachment store, or to another machine while
  this host has no relay blob store is refused `unsupported:attachments` before anything is read or sent. A typed (console) Copilot or
  Claude session takes them directly (slice S3), as a person's attached reply goes (host-replies.md): idle only, never queued, and never
  through the delivery lane, which journals text only. The host claims them under the sender's
  principal, stages them and types each as `@path` ahead of the framed words. Copilot's go with no fenced handoff, so only an allow-all
  Copilot target takes them; a strict-composer (`ask`) Copilot target, promised the guarded handoff, refuses files `unsupported:attachments`
  before any key. Claude's go in the fenced handoff, `@path` mentions and all, into a box proven empty: a draft,
  turn or dialog drawn before any key, between chunks or before Enter stops it, and a Claude screen that still shows a turn or a dialog
  refuses `busy` even when discovery says idle. A Codex session, and a request the lane already holds or its journal names (even with the lane off), refuse files
  `unsupported:attachments`, before anything is typed. A file the replier cannot claim or stage is refused `attachmentFailed: <why>`
  with nothing typed.
- **How, on this machine.** The host, running as the same user as the agent, reads each file, hashes it, and puts it in its attachment
  store in 11 KiB chunks under the sender's principal `agent:<machine>/<session>`, the peer the inbox claims it as. A file that changes
  while it is read fails the store's sha256 check and is refused. The relay message names each file `{id, name, size, sha256}`.
- **How, to another machine.** The target must be present now: a message with files is never held for a host that is away, nor sent on
  the relay-message route, and its sender custody is not held for resend (a resend would carry the text alone); an absent target is
  refused `noSuchMachine`. The sending host hashes each file and seals it into the relay's [blob store](blobs.md) for the target host
  (each at most the store's limit, 100 MiB). It then asks the target host, on their end-to-end channel, with host operation
  `agent.lite.attach` `{session, files: [{id, name, size, sha256, blob: {id, key}}]}`. The target takes it only from a host of the same
  account it trusts as for `agent.lite.send`, and only with its lite mode on and a blob store; it starts fetching each blob into its own
  attachment store under `agent:<sending device id>/<session>` (the device id from the channel, never the body) and answers
  `{files: [{id, received, complete} | {id, error}]}` or `{refused: <code>}`. The sender asks again every second until every file is
  complete, for at most 20 minutes, then signs and sends the message exactly as on this machine. A fetch that fails (the blob is not
  what was sealed, or the store refused it) is refused `attachmentFailed: <name>: <why>`, and the sender forgets its blobs; a target
  that does not know the operation (an older host) is refused `unsupported:attachments`. Nothing is signed or sent in either case. The
  CLI and MCP wait up to 22 minutes for a send with files. Fetched copies nobody claims expire with the target store's hold.
- **What is signed.** With no files the envelope binds the text's UTF-8 bytes, as before. With files it binds byte `0xFF` (never the
  start of UTF-8 text), then `agent-bridge files v1\n<count>\n`, then per file `<sha256> <size> <name UTF-8 byte length> <name>\n`, then
  the text. Ids are not bound. A changed file list is data the envelope did not sign, and is refused.
- **Retries.** Each id is derived (HMAC-SHA256 under a key the host process keeps in memory) from the sender, the request, the file's
  position, sha256, size and name, so a retry of the same request puts the same files under the same ids and is the same mail to the
  inbox, not an identity conflict. To another machine each attempt seals its files afresh; the target matches a file it holds by id,
  name, size and sha256, never by blob, so a retry finds what it already has (fetching it once, from the blob first named) and the
  sender deletes each blob once the target reports its file whole. A file the target no longer holds is fetched from the fresh blob.
  An older target that matches by blob refuses such a retry `attachmentFailed` (started differently) until its hold expires. The sender's
  credential and the mode are checked again after the files are read and again after another machine has fetched them; if either
  changed meanwhile nothing is signed and the copies are discarded.
- **Custody.** The inbox claims, stages and names the files in the mail exactly as it does an owner reply's uploads (the keeper sends
  each as an image or `resource_link`). The sender discards its copies when the outcome is not delivered, queued or unconfirmed;
  unclaimed copies expire with the store's hold (15 minutes). Agents' files take at most 16 of the store's 32 slots together and
  10 per sending agent, so they never take the slots a person's uploads need; past either, the send is refused with the reason
  and nothing is sent (`unsupported:attachments` on this machine, as for a full store, `attachmentFailed` from another machine).

<a id="receipt-lookup-for-an-unconfirmed-send-design-slices-1-to-3"></a>

## Receipt lookup for an unconfirmed send (slices 1 to 3)

When a send ends `unconfirmed` (no acknowledgement in 10 s, the channel lost, or the mode switched off while waiting) the sender
cannot say whether the text was typed, and `reply-session` prints "Delivery is uncertain; Receipt lookup is unavailable; do not
resend automatically". On one machine that was 190 of 1,384 sends in about twelve hours (14%). A channel that never opened, whatever
ended the open (an I/O error, a refused or failed handshake, a closed relay socket, no answer), is not a lost channel: nothing was
sent, so the send is offline and the sender's custody holds it for resend under the same request id (#7502). The receiver/probe and pipe foundation A
are merged ([A](https://github.com/danswett/agent-bridge/pull/5250)); sender B is built ([#8954](https://github.com/danswett/agent-bridge/issues/8954)) for
direct sends: a probe goes only to this host or a host present now whose `presence` entry lists `receipt` in `caps`
([roster.md](roster.md#presence-caps), #9133; a strict older host can drop the link on an unknown frame and lists none), so any
other peer answers `unknown` with `lookup:unsupported` and nothing is sent. A reply send (`replyTo`) answers the
same without a probe, since a receipt carries no reply marker. Relay-route sends keep no record.
Fleet-tool slice 3 is **DEFERRED**. No new envelope action is added: the vectors in `docs/protocol/vectors/agent-envelope.json` do not change.

**What already holds.** The envelope id is the request id. The receiver remembers `peer/request` for 150 s (in memory, at most 4,096
ids, a restart forgets them), and a same-id offer from the same peer never types a second time: it is refused `replay` (or, with the
lane, answered from the lane's own same-id query). An envelope lives 120 s. What is missing is an answer: `replay` does not say what the
first attempt became. The receiver journal/probe answers it; that alone does not add sender retention or pipe lookup support.

**Two different things, never mixed (a, b).** A lookup can fail in two ways that look alike and mean opposite things.

* **(a) The journaled outcome of the first attempt.** `receipt` carries the outcome in `code`; only `receipt-refused` with its refusal
  code proves "not delivered". An older `receipt` with `refused:<code>` may follow typing: a sender treats it as `unknown`.
* **(b) Anything that goes wrong with the lookup itself.** A `refused` acknowledgement to the probe (`off` or killed, `rate`,
  `notPeer`, `notSameAccount`, `malformed`, `busy` (the replay memory is full), `peerError`, `lite-action` from a host that does not know the probe, any envelope code), a timeout, a lost
  channel, an offline host, an unreadable answer, or `status: "unknown"`. Nothing was learned and the text may have been typed: the send
  stays uncertain. A lookup result never feeds `reply-session`'s busy retry or the Home Assistant fallback, and never invites a resend.

**Landed receiver contract (items 1 to 3); sender B requirements (item 4) and deferred fleet tool (item 5).**

1. **Receiver journal.** Beside the replay id the receiver records what the first attempt became, exactly as it acknowledged it and
   nothing stronger: `in-flight`, `delivered`, `refused` with its code, or the lane's `pending`/`queued`/`unconfirmed`. If delivery throws
   or is cancelled after keys may have gone, the journal records `unconfirmed` (code `deliveryFailed`), never `refused`. The same 150 s
   and 4,096 bounds; no text, no name. A refusal at the door, before an id is remembered (mode, channel, signature, lifetime), is not
   recorded, and a probe of it answers `unknown`. The journal entry also keeps the signed principal of the original request (the session,
   or a script's identity), account and target session: only that account's sender on that peer can read that target's receipt,
   and an id reused by another sender or with other text is refused `replay` before it can answer for or advance the first receipt.
   Older receivers do not bind the account/target and cannot prove that ownership. A refusal the replier does not prove sent no
   keys (or a rate or reply-marker refusal before history is read) is journaled `unconfirmed`, never `refused`.
   Once recorded, `delivered` is terminal: an older overlapping delivery or replay result cannot replace that confirmation.
   Every completion is bound to the admitted entry's generation, so an expired delivery or replay cannot change a fresh entry reusing the same peer/request key.
2. **A probe that never types.** A lookup is a new signed lite envelope carrying the existing `session.read` action (in the lite profile
   it means only this; `LiteProfile.Check` still accepts only `session.reply`, and the probe check accepts only `session.read`, so
   neither is taken for the other), the original request id in the signed `request` field, and empty data, sealed by the same device
   and agent signing key. A probe with text is refused `malformed`. The receiver checks it like any lite envelope, then only looks the
   id up: it never reaches delivery, and never adds the id to the replay memory (a replayed probe only reads again). Probes have their
   own budget, 6 a minute per asking peer and request id, apart from the pair's delivery budget. An old host refuses the probe as
   `lite-action` (case b). A later change to the probe is a different action or answer status, never a silent reinterpretation.
3. **The answer.** `receipt` carries `delivered`, `pending`, `queued`, `unconfirmed` or `in-flight` in `code`; `receipt-refused` carries
   a proven refusal code; `unknown` has no code. `request` is the asked id; no session or text is exposed. Unproven refusals, including
   legacy restart/reoffers without history, stay `unconfirmed`. An answer from the replay memory carries the first-seen signed
   `dataSha256`, unchanged by reoffers or completion; a durable-record answer carries it only as the durable answer below allows, and
   otherwise none. A sender must require it to match the text it sent, and never takes an answer without it as proof.
4. **Sender B contract: a small record, not the envelope.** For a send that ends `unconfirmed`, the sender's host must keep the request id, target
   machine, session and credential in memory until signed `issuedAt` + 120 s (at most 64 entries per credential, 256 total;
   all credentials' expired records pruned on insert/lookup, oldest evicted at capacity, all lost on restart) and serve `agent.receipt { request }`. Caller rules are
   `agent.send`'s: an agent connection with its session credential, the same scope, the same refusals; script connections are
   refused; an audit entry like `agent.send`'s. A request id that is unknown, or was made by another credential, is refused locally as
   unknown and sent nowhere. See [agent operations](agent-operations.md) and [the pipe contract](local-pipe.md#agentreceipt-ap5-lite).
5. **Fleet tool (deferred).** After `unconfirmed`, the planned `reply-session` lookup asks `agent.receipt` up to three times, 5 s apart (about 40 s with each ask up to
   10 s, while it holds its send lock; the whole lookup is capped at 45 s), and prints: delivered (confirmed by receipt); accepted when
   the receipt is `queued` (exit 6, #3828); not delivered, with the code, only for a `receipt-refused` answer (a); and for everything else
   (`in-flight`, `pending`, `unconfirmed`, `unknown`, no answer, any lookup failure, b) uncertain, exit 2, with today's sentence. `unknown`
   never means not delivered: the original may still arrive inside its 120 s. After 150 s, a host restart or no answer the send stays
   uncertain and is never resent. This is not an exactly-once guarantee.
   This prospective receipt mapping does not change an **initial** `pending` or `queued`
   acknowledgement: the Fleet messenger returns exit 6 for either, as described in the
   [queueable relay adapter](#queueable-relay-adapter-phase-1-wired-on-for-fresh-installs).

**Durable answer and the sender's own lookup (Eng ruling, Dec 14).** The receiver now answers a probe from its durable record
first: the lane's journal or the mailbox row for that request, sender principal and target (`ILiteReceiptRecord`, `LiteDeliver`), so a
pending answer can be told the lane's later outcome (delivered or queued), and the receiver's state outlives the 150 s replay memory and a
restart (but see the digest rule below for what a sender may take as proof). A `delivered` in the replay memory still
wins; a request the record does not hold for that sender, or one it refused or dropped, falls back to the replay memory, then
`unknown`. The sender no longer waits for a fleet tool: when a direct lite send's acknowledgement times out or its channel is lost
(and messaging is still on), `AgentLiteSender` sends up to three probes (1 s, then 2 s apart, each bounded to 3 s) before it reports.
`receipt delivered` reports delivered; `receipt queued` (held durably) reports queued, never unconfirmed; anything else after the
last probe, an `unknown`, or a refused probe leaves the send `unconfirmed` with its original code. Either success is believed only for
this text (P1, #7458): the receipt's `dataSha256` must equal the digest of the text this send sealed, so a reused id with edited text
whose refusal was lost never borrows the earlier message's outcome. The durable record binds its body only by HMAC, so its answer carries
a digest only from an attempt of the same request whose body the lane itself took against that record (a lane offer that was not
refused); after a restart, or behind an inbox, refused or rate-limited attempt, it carries none and the send stays `unconfirmed`. A receipt carries no reply marker, so a
reply send (`replyTo`) is not looked up. The original is never sent again
and never under a new id. Switched off or killed, nothing is asked. `agent.receipt` (`ILiteReceipts`) is a separate slice.

**Limits that stay.** The replay journal is memory only (a restart forgets it, and the durable record above cannot prove a body without it, so a lookup after one stays `unconfirmed` or is `unknown`); beyond the envelope's 120 s
a lookup cannot be made; the Home Assistant fallback keeps its own separate memory, so a double delivery across the two routes remains
the known rare limit above. Sender B must return `unknown` with `lookup:off` when the mode is off or killed, for the caller's own
record only: another credential's or an unknown request stays `unknownRequest` whatever the mode.
An in-flight lookup must watch the same mode as a send: switching off cancels it, returning `unknown` with `lookup:off`.
Caller cancellation must propagate; an ordinary timeout stays `unknown` with `lookup:timeout`.
A channel that finishes opening after cancellation must close without sending the probe; late faults must be observed.

**Slices** (each at most 400 lines, tests first): (1) receiver journal, the probe check and the answer, with spy tests that a probe never
reaches delivery, a reply is not accepted as a probe and the reverse, and a tampered action fails the signature (an empty reply is
also refused by `LiteDeliver`) is merged; (2A) pipe/contracts foundation is merged; (2B) sender lookup is built (#8954);
(3) `reply-session` remains DEFERRED. This documentation prerequisite enables no lookup, rollout or full receipt-feature completion.

**Decided (owner; recorded by the Chief on #3875).** (a) A **strict probe**: a lookup only reads the outcome and never types; an
unseen id answers `unknown`. Exactly-once resend (a re-offer that delivers an unseen id late) is not part of this design. (b) The
journal is **memory only, 150 s**: a restart forgets it. The durable answer above (Eng, Dec 14) can still report the lane's outcome
after one, but without a digest, so the sender's lookup stays `unconfirmed` (#7458).

### Durable lane terminal prerequisite

[Terminal outcomes](https://github.com/danswett/agent-bridge/issues/5315) add a **host-store prerequisite only**,
separate from the 150-second receiver replay memory above. Production `AgentLiteSender` implements
`ILiteReceipts` from the 120-second sender record only (#8954); it reads no durable terminal. This is not end-to-end sender status support.

The existing lane `delivery.jsonl` records the first terminal fact for a request UUID in the same flushed
append as its delivery transition: `delivered`, `targetEnded`, or `refused` with a named cause.
`At` is the host's UTC terminal-record time, not a read receipt. Later writes/reoffers cannot replace it or
hand the request off again, including after restart. Acknowledgement preserves the first delivered time.
A domain-separated metadata HMAC authenticates this fact without keeping message text; the existing body
MAC still binds reoffers/recovered payloads. Invalid terminal metadata refuses journal opening.
Older records without this evidence are not upgraded to authenticated terminal receipts.
Older builds that do not recognize the new `refused` journal state fail closed when opening it;
rollback must not strip or rewrite delivery evidence.

The internal host call is `DeliveryJournal.Terminal(Guid request, string target, DeliverySender sender)`;
it returns `DeliveryTerminalOutcome(Request, Outcome, At, Code)` or null, never another sender/target's fact.
The existing scheduler `Query(request, target, sender)` uses it before conservative restart history and
includes `At` and the stable code. A terminal drop remains `Dropped` in that internal status API.
`targetEnded` consumes the existing drop reason from [queue-target-ended](https://github.com/danswett/agent-bridge/pull/5311);
this slice does not copy or enable that PR's target-lifecycle wiring.
Named refusal causes are `revokedAuthority`, `pendingPayloadUnavailable`, `noDispatcher`, `authorityChanged`,
`laneStopped`, `invalidDurableBinding`, `queueUnavailable`, `priorityRefused`, `discarded` (the receiving person
discarded it from the queue), and `deliveryDropped` for other pre-handoff drops. `tooLargeToVerify` refuses, with nothing typed, a request whose framed text alone exceeds
the target's visible composer: at send time from a fresh read of that composer, or, when that read was unreadable or the window
shrank after it, once at the first delivery attempt (a same-UUID replay then reads it). It is never retried, and later requests drain.
Invalid identities/UUID collisions never overwrite the admitted request.
An authenticated admission refusal is final for that UUID even if its cause later clears; retrying the
same UUID cannot renew authority, alter priority or enqueue it. A cold unavailable lane records nothing.
Pending/queued/busy are interim. A headless (inbox-owned) target whose inbox takes no custody, because its store cannot be opened or
refuses for now, answers `pending` with code `inbox-busy: <reason>` (#10507): as far as the inbox knows nothing is held, so a
retry under a new request id is expected, though a store failure after admission (a sign-out racing it) can make that retry a
duplicate (#10526). Any other `pending` is held, by the target's lane or mailbox or by the sending host's outbox (`held: ...`,
`pending: host-updating`), and a retry under a new id would deliver a copy. A host before #10507 sends the bare reason.
A possibly submitted request stays `unconfirmed` if confirmation cannot
be durably written; it is never fabricated as delivered or as a safe-to-resend refusal.

**Next sender-adapter slice, not emitted today:** keep the original request's credential, account and target past the 120-second record,
and extend the `ILiteReceipts` reply additively with `at`. Reuse the existing authenticated
pipe call (lowercase canonical UUID), never a new channel:

```json
{ "id": 3, "op": "agent.receipt", "data": { "request": "01234567-89ab-cdef-0123-456789abcdef" } }
```

Its terminal result data is `{ "request": "<same UUID>", "outcome": "delivered", "at": "<UTC ISO-8601>" }`,
`{ "request": "<same UUID>", "outcome": "targetEnded" }`, or
`{ "request": "<same UUID>", "outcome": "refused", "code": "<named cause>" }`.
Keep [the existing caller/audit/unknown rules](local-pipe.md#agentreceipt-ap5-lite); null/lookup failure
never means not delivered. The receiver's durable adapter for remote senders, relay message-put
sender-status propagation/reconnect handling, and Fleet's wait are separate remaining slices.

## Turn it on (a person at each machine, in the agreed order)

1. Nothing to set for the mode itself: a signed-in host with no `agentMessaging.remote` key is `own-account`
   ([host-config](../host-config.md)). A machine that was killed or set to `"off"` needs a person there to set
   `agentMessaging.remote` to `own-account` (`agentMessaging.scope` alone does not re-enable a killed machine); changes need no restart.
   On an owner-approved receiving machine, set `agentMessaging.remote` to `own-account` explicitly. For the existing list path, set `agentMessaging.allowAllTargets` to `true`, list exact session ids in `agentMessaging.allowAllTargetSessions`, and set `agentMessaging.allowAllLaunchedTargets` to `false` so only the listed ids receive. Left absent, `agentMessaging.allowAllLaunchedTargets` is on (#5884) and reaches all live launches recorded by this host in any permission mode without maintaining ids; it never admits hand-started sessions. A person setting it to `false` leaves only the existing master-plus-list grants; disabling both paths refuses all launched targets. Neither changes launch authority, trust or person-only prompt answers.
2. Nothing to pin: every other host signed in to the same account and present on the relay is a peer. The legacy
   `peers` commands and `own-peers.json` no longer decide who may send or kill.
3. After each machine, send one message each way with the machines already on, then do the next.

## Turn it off

1. Fleet: set the repo variable `FLEET_RELAY_MSG` to `off` in the private fleet repository. The messenger script (fleet issues #36 and #56) reads it at least every 30 seconds, so messengers are back on Home Assistant within about
   a minute. This alone restores messaging.
2. Then run `agent-bridge-host agents lite kill [--profile <name>]` (L6) at a machine's own command line; it is
   refused inside an agent session. It turns that machine off at once: it saves a new kill epoch, sets
   `agentMessaging.remote` to `off` and cancels the sends in flight there (they end `unconfirmed`). If the setting
   cannot be written (any section of `config.json` has a problem, `agentMessaging` or a name read as it included), the kill record holds the
   machine off (the command exits 0 when it does; it exits 1 if messaging is still on afterwards), across restarts, until a start can write the setting off.
   If the kill epoch itself cannot be saved, the command exits 1 even with the setting off, because the running
   host pushes only the saved epoch and no other machine would be told; fix the folder and run it again. Within about 5 seconds the running host
   tells each host the relay lists as present on this account, which turns off too; it retries a host that
   answers with an error or has not taken the epoch. A kill is believed only from such a host whose channel key
   matches its device id (no pin), through the push, the epoch on a lite send, or an ack; it only ever turns the
   mode off. A machine offline at the kill learns it at its next lite exchange, including a message received
   while already off: the trusted peer's higher epoch is saved before the mode check or envelope processing.
   A lower epoch never re-enables it. Untrusted peers' epochs are ignored and logged, even while off.
3. One machine only: set `agentMessaging.remote` (or `agentMessaging.scope`) to `off`; it holds from the next message, and the
   default never overrides an explicit `"off"` in either key.
4. Turning back on takes a person at that machine setting `agentMessaging.remote` to `own-account`. Nothing remote
   can, and after a recorded kill removing the key (`config unset`) does not either, nor does `agentMessaging.scope`
   (even `same-person`): that explicit `remote` value is the only thing that does.

Verification while on is the receiver's acceptance boundary. A kill before that boundary refuses `off`;
an accepted delivery may finish and acknowledge `delivered` after the flip. A sender still waiting when
its mode turns off returns `unconfirmed` with reason `mode switched off`, including when the acknowledgement
itself carries the newer kill epoch. The next sender call returns `off` without opening a channel.
An off receiver may acknowledge a refusal before verifying a request id; that still reports `refused: off`,
not an unreadable acknowledgement, unless its epoch first switches the sender off.

**Roll back at once** on any one of: more than 1 percent of messages late or lost; p99 delivery over 250 ms for
10 minutes; the relay down for more than 2 minutes; or any message delivered to the wrong session. Then tell the
owner which one tripped.

## When it fails

Receiver refusals, in the order they are checked:

| Code | Meaning |
| --- | --- |
| `off` | the mode is off or killed on the target, or the request carried a newer kill epoch |
| `notSameAccount` | the sender is not a host the relay lists as present on this signed-in account |
| `notPeer` | the channel's static key does not hash to the sender's device id |
| `malformed`, envelope codes | no `signPoint` (the sender's agent signing key); unsigned, bad signature, expired, from the future, another account, not the reply action, lacks the lite markers, or the text is not bound or too long (each has its own code) |
| `replay` | this request was already seen |
| `rate` | the pair went over its limit |
| `notReplyTarget` | the target is not a session this host can type into. The lane supports Copilot, Claude and Codex under the same signed account, launch/grant and process-incarnation fences. With the lane off, legacy delivery still supports only Copilot and Claude; unknown adapters always refuse. Claude lane composers must be strictly empty; legacy suggestions/commands retain their existing rules. A lost grant, kill switch or account stops the final keys |
| `busy` | on the legacy path the target is not idle, including a Copilot turn in the [background-only wait](#copilot-background-only-wait) (a working Claude too, unless `agentMessaging.claudeBusyQueue` is on, default off), or the duplicate memory is full. With `laneDelivery` on, an authorized working Copilot, Claude or Codex offer instead becomes `pending`/`queued`; a refused journal or a question pending at admission returns `refused` with code `busy`, without enqueueing or typing. A question arising after admission keeps the accepted item waiting |
| `laneStopped` | the enabled lane's delivery pump is stopped or globally faulted, including a stop while target authorization is awaited, so this call accepted no new offer, even if the lane was never built. Final: never retried or sent over Home Assistant. An already built lane preserves authenticated prior UUID outcomes; a cold stopped lane does not open history, so its refusal says nothing about an earlier attempt |
| `composerNotEmpty` | someone has typed in the target's input box; nothing was typed |
| `queueHeld` | a relay message to this session is still held in Claude's own queue (proposed, with `agentMessaging.claudeBusyQueue`); nothing was typed. Final: not retried and never sent over Home Assistant, which `busy` would allow |
| `statusFull` | the host's status store for busy-Claude sends is full (proposed, same flag); nothing was typed. Final, as `queueHeld` |
| `noSuchSession` | the target session does not exist, or the target is a node id that no live session or more than one maps to, (discovery held is `sessionResolutionIncomplete`, below). A fresh Copilot session with no `events.jsonl` yet also fails closed at the typing fence (including a full id); retry after its first transcript event |
| `sessionResolutionIncomplete` | the target is a node id that did not resolve, or stopped resolving before typing, while discovery was held: its session's agent held, the hold changed during the lookup, or no single listed session maps to it, so a live session may not be listed yet. Nothing was typed; retry after a few seconds. Final for the sender's HA fallback, as `noSuchSession` is (docs/design/reply-deduplication.md; #1396) |

What the sender gets, and what the legacy fleet messenger does (report-only, outside this host cut).
These historical fallback rows describe external scripts, not a host fallback or permission to
resolve names. The ID-first refusal contract above takes precedence for identity failures.
For `slipgates-fleet/tools/reply-session.ps1`, an initial `pending` or `queued` result is exit 6,
never a resend or HA fallback; fleet-tool receipt lookup remains deferred independently of the host slices above.

| Outcome | The messenger |
| --- | --- |
| `delivered` | success; the only success |
| `refused` with `badMachine` or `noSuchMachine` | final identity failure naming the device ID; no name, fragment or HA fallback |
| `off` (including the mode turned off while the signing key was made; nothing sent) or `undeliverable` (machine offline and not held, nothing queued; a device id matches only the present host with that id, never a host name) | falls back to Home Assistant once |
| `pending` with code `held: ...` (#6952: an agent's send to a host offline now, or absent but present to this sender within 24 h, held by the sending host and resent under the same request id when that host is back) | exit 6: no resend and no fallback |
| `pending` with code `pending: host-updating` and optional `retryAfter` seconds (e-s: the absent host's update supervisor reports a matching open generation; held and resent the same way; `retryAfter` is a hint, at most 120) | exit 6: no resend and no fallback |
| `unconfirmed` (no acknowledgement in 10 seconds, or the mode went off while waiting) | no fallback over any transport: the first message may already have been typed, so a resend could deliver it twice. The sender B contract above specifies bounded receipt lookup, but fleet-tool slice 3 is deferred: today's `reply-session` still reports uncertainty. A host restart loses lookup records; no missing record or lookup failure proves non-delivery. |
| `refused` with `busy` or `notReplyTarget` | falls back to Home Assistant once; such a refusal means nothing was typed: Lite refuses before any key goes, which is its own proof until the planned `KeyDisposition.NoKeysSent` exists (reply-deduplication.md, cut 3), after which the fallback requires it. Never after a queued (Accepted) or `unconfirmed` result |
| `refused` with `rate` | final failure shown to the sender; never sent over Home Assistant |
| `refused` with `senderRate` | the sending host's own 6-a-minute pair cap (#5412); nothing left the host, so it carries `nothingSent` and an `--expects-reply` send reports it `refused`. Final, as `rate` |
| `refused` with `queueHeld` or `statusFull` | final failure shown to the sender; never retried and never sent over Home Assistant (a `busy` code here would bypass the depth cap) |
| `refused` with `laneStopped` | final failure shown to the sender; never retried or sent over Home Assistant, which would bypass the stopped lane |
| any other `refused` (other account, replay, size, and so on) | final failure shown to the sender |

## Acceptance tests (tick before cut-over)

**Legacy idle-path checks:** run on staging, then production, with two approved machines first and the other two joining after.
These legacy checks do not describe Phase 1 host queue admission and are not a new
live-run grant. With `laneDelivery` on, an authorized busy Copilot offer instead
returns `pending`/exit 6, waits idle/empty (holding through the Copilot [background-only wait](#copilot-background-only-wait)), and has no blind handoff replay.

- [ ] 12 ordered pairs of the four machines, 50 messages each: all delivered once and acknowledged within 30 seconds; fallbacks counted, and more than about 2 percent on a healthy relay fails.
- [ ] Relay duplicates: the same message id sent twice over the relay inside 2 minutes is delivered once; 20 races from two machines at once lose nothing and duplicate nothing on the relay route. Not tested for once-only across relay and Home Assistant (known limit above).
- [ ] Relay unreachable: messages arrive through Home Assistant. Target offline: a fast, clear failure.
- [ ] Busy target (a working Claude too, with the proposed flag off) and non-empty input box: refused, nothing typed. Other account, absent host and wrong static key: refused, nothing typed.
- [ ] A fresh install has the mode on only when signed in with a present same-account peer; signed out it sends and receives nothing; after a kill it stays off across restarts; a malformed or unreadable setting is off. A 60 KB message is refused at the cap by MCP and to another machine, and goes as a saved file by CLI to this host; a one-character message is delivered.
- [ ] The 7th message in a minute from one pair is refused as `rate` and not retried over Home Assistant; another pair is unaffected.
- [ ] A deliberate refusal case and authorized coordinator/builder delivery are checked without a transport fallback. An `ask` launch receives under the same grants and guards as an allow-all launch. A host restart keeps recorded launch targets only with current person-enabled grants; a changed pid, reused pid with another start time, or corrupt launch file refuses them. Hand-started sessions are always `notReplyTarget`.
- [ ] Delivered text carries the prefix line. A live recorded launched session (any permission mode) receives only when idle (never in the Copilot [background-only wait](#copilot-background-only-wait); a working Claude too, only with `agentMessaging.claudeBusyQueue` on, after the [qualification plan](../design/busy-claude-queue-qualification.md)), explicit remote is on, and the existing master-plus-list grant or the all-launched switch (on when absent, #5884) is on. Restart preserves it; an explicit `false`, invalid or off value preserves the list path. The receiver rechecks its kill switch, remote setting, grant, process generation and signed-in account (the envelope's account) on admission, after waiting for the shared typing slot and immediately before injection; remote off, a revoked grant, kill, or an account switch meanwhile, or no account at all (including during a same-host send), types nothing, and the account case is refused as `notSameAccount`.
- [ ] Fleet switch off: every messenger is back on Home Assistant within 60 seconds. Per-machine kill: that machine stops using the relay at once (it refuses with `off`) and messengers fall back to Home Assistant.

## Home Assistant retirement checklist (tick after the 24 hour soak of all four machines)

- [ ] Every fleet coordinator machine runs this mode with a passing one-message check each way.
- [ ] The fleet switch, the per-machine kill and the fallback have each been exercised once.
- [ ] Only owner-approved machines keep either allow-all path on: the existing master plus exact ids, or the all-launched messaging switch (on when absent since #5884; set `false` on any other machine).
- [ ] No sender still writes the Home Assistant reply payload.
- [ ] A week has passed with no Home Assistant reply-path use.
- [ ] Before any rollout beyond the owner: the roster, durable duplicate memory and full audit log are built.
