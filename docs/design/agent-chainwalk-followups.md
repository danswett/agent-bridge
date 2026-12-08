# Agent chain-walk: anchors, federation budgets and local hops

**Design only; not implemented or activated.** Part of
[agent messaging](https://github.com/danswett/agent-bridge/issues/728), addressing
[the final chain-walk follow-ups](https://github.com/danswett/agent-bridge/issues/626).
This companion decides the full AP5 chain contract below; it grants no runtime,
launch, connector-answer, configuration or landing authority.

For this contract it supersedes the conflicting chain details in
[agent-principals sections 4.3, 4.7, 5.4 and 7.5](agent-principals.md).
Their roster, channel, authorization, provenance, delivery and consent gates remain.
The [AP5-lite profile](agent-principals.md#ap5-lite-slice-l2-the-lite-envelope-profile-and-agent-signing-key-728-1350)
is separate: do not enable federation or claim full chain verification through it.

## Evidence and overlap

Inspected main:
[83e9760aa432c9f61966dbb277ab9ac04e18d6c1](https://github.com/danswett/agent-bridge/commit/83e9760aa432c9f61966dbb277ab9ac04e18d6c1).
The assigned issue had no comments in the single startup read.

The existing design's section 4.7 rebuilds `via` from walked senders without the
anchor's peer. Section 7.5 gives every incoming link envelope fresh accounting.
Section 5.4 describes local hops, but section 4.6 has no signed local predecessor.
Section 9.1/Q26 leaves future connector form answers without a chain-reset rule.

Current [EnvelopeBody](../../src/AgentBridge.AgentEnvelope/EnvelopeBody.cs) has
neither anchor nor link fields, and requires a predecessor-free chain to be a fresh
request with one message and one sender.
[Envelope.Verify](../../src/AgentBridge.AgentEnvelope/Envelope.cs) checks present
delivery lifetime; it is not a historical-evidence verifier.
[AgentConversations](../../src/AgentBridge.Host/AgentConversations.cs) is explicitly
local-only, in-memory and unwired; it is not a federation journal.
These are implementation seams, not claims that the full design already ships.

One batched read found these open design PRs touching separate documents:
[busy delivery](https://github.com/danswett/agent-bridge/pull/5462),
[load placement](https://github.com/danswett/agent-bridge/pull/5456),
[form waiting](https://github.com/danswett/agent-bridge/pull/5469) and
[fleet permissions](https://github.com/danswett/agent-bridge/pull/5457).
This document changes none of their intake, protected-input, placement or grant
decisions. Implementation owners must recheck source custody before their cuts.

## 1. Anchor travels with the external entry

Under [host signing, option 4.2(a)](agent-principals.md#42-what-signs-it-q1),
the first own-account envelope after a verified federation ingress replaces
`prev` with a host-signed `anchor`. It contains `link`, `envelope`, `account`,
`machine`, `session` and `peerRoot`. The first five identify the admitted link,
the exact incoming envelope hash and its authenticated peer sender. `peerRoot`
is that envelope's opaque conversation tag, for section 2 accounting.
All are inside the signed body; agents cannot supply or edit them.

Illustrative anchored `chain` for R sending to S; placeholders are not wire values:

```json
{
  "root": "<hash of the verified incoming link envelope E>",
  "lineage": "<receiving account's UUID accounting lineage>",
  "rootAt": 1796472000,
  "anchor": {
    "link": "<receiving account's link id>",
    "envelope": "<hash of E>",
    "account": "<peer account>",
    "machine": "<authenticated peer host>",
    "session": "<peer sender>",
    "peerRoot": "<opaque tag from E.chain.root>"
  },
  "depth": 3,
  "messages": 2,
  "via": [
    { "account": "<peer account>", "machine": "<peer host>", "session": "<peer sender>" },
    { "account": "<own account>", "machine": "<R host>", "session": "<R>" }
  ]
}
```

`root == anchor.envelope` is mandatory at the terminal anchored envelope.
`prev` and `anchor` are mutually exclusive. A later own-account hop uses `prev`;
the walker obtains the terminal anchor through that predecessor chain.
An ordinary person-originated root has neither field and keeps the existing
`root == request`, one-message, one-sender rule.

The ingress host retains E's authenticated admission evidence, without its text.
It checks the anchor fields against E, its link context and E's verified sender.
Another own-account host accepts that attestation only from an active, fresh,
rostered signing host. It must itself hold the same live receiving-account link
record, with matching peer account. `anchor.machine` must be in its current peer
host statement, and the attesting ingress host in this side's expose statement.
Missing link state is
a refusal, not an invitation to trust the peer directly or query another account.
Before every action, recheck the live link and current active/fresh roster status
of every own-account signer, including cached and historical middle hops.

Rebuild oldest to newest: seed `via` with the anchor's
`{ account, machine, session }`, then append each verified hop's sender only on
its first occurrence. Deduplicate by that entire tuple, not bare session ID.
Append the current sender, compare the claimed list exactly, and compute depth
from that list plus the destination. A launch destination binds through its
signed `launch.result` session and instance. Do not count an attestation as a hop.

Thus peer -> R -> S has `[peer, R]` on R's envelope, depth 3 including S.
S -> X has `[peer, R, S]`, depth 4 including X, and is refused at default depth 3.
R/S remain externally tainted and ineligible for O regardless of what the peer
claims. A same-account coordination group cannot absorb the external entry.

## 2. Separate walk roots from durable federation accounting

**Decision:** retain `root == anchor.envelope` for the walk, but use a durable
own-account UUID `lineage` for accounting. `(own profile/account, link ID,
peer account, peerRoot)` is an alias to that lineage. This refines the issue's
proposed `(link, peer's claimed root)` mapping: different ingress hashes and
locally issued cross-link tags can alias one budget, never establish fresh time.

The immutable link ID IS its incarnation under section 7.3; statement versions,
grant narrowing and freshness renewal never change the alias or its budget.
Tombstoned links stay dead; reconnecting requires a new link ID and consent.
No cross-account lineage, internal `prev`, anchor, session list or envelope
history is disclosed.

For a locally person-originated conversation's first egress on a link, the host
creates and retains one random UUID tag for that lineage/link pair.
Tags and lineages use the existing canonical request UUID grammar/length.
On a negotiated link-bound envelope, `target.link` identifies the admitted link,
`chain.root` is the tag, `depth` is 2, `messages` is 1, `rootAt` is the issuer's
retained lineage time, and `via` is the current sender alone. No `prev`, anchor
or lineage travels across accounts. On ingress ignore those counter/time claims
and charge the receiving lineage on the local clock. This exceptional shape is
valid ONLY with the negotiated federation capability and link-bound target.
An own-account predecessor-free envelope still needs the ordinary fresh-root
rules or a valid anchor, never merely `root != request`.

An agent-driven reply returning over the SAME link preserves the incoming tag,
not its anchored hash. There is ONE tag per lineage/link pair, either direction:
egress reuses an existing inbound or outbound tag, including a return to a link
after visiting another link. Mint a tag only if the pair has none; inherit the
lineage's earliest time, path floor and charged count.
A returning tag resolves that alias back to the existing
lineage. Thus L1 -> R -> L2 -> R -> L1 cannot reset time/count through alternating
links. If an association is lost, refuse, never mint a replacement tag.
Unsolicited new peer tags create a new receiving lineage; peer claims alone
cannot join unrelated existing lineages or authorize a reset of a carried one.

On first authenticated ingress, atomically establish `firstReceiptAt` on the
receiving host's clock for a new lineage. An existing outbound alias inherits
its lineage's original local root time, never first-return time.
Subsequent alias-resolved ingress/egress:

1. Never advance `firstReceiptAt`; ignore the peer's claimed `rootAt`.
2. Charge a distinct agent command once, keyed by authenticated issuer identity
   and request UUID; identical retries return retained disposition, not a new
   charge. Changed bytes for the same request refuse under durable replay rules.
3. Atomically reserve/check the next count before signing or admitting an effect.
   Early validation refusals cost no conversation message. A held/queued admitted
   request retains its reservation; uncertainty never refunds it or renews time.
4. Enforce the largest of the verified path floor, signed own-host count and
   locally charged count. Do not trust an external `messages: 1` as a reset.

Every full-chain own-account envelope carries signed `chain.lineage`, inherited
from its verified driver; a person-root lineage equals its root request UUID.
This applies only to own-account hops; the negotiated, link-discriminated
cross-account shape deliberately carries no lineage.
The ingress host creates the lineage for a genuinely new peer tag and binds its
alias in the journal. Forwarded `rootAt`/message floors retain its time/charges,
not the latest E's receipt. Receiving own hosts key counters by account+lineage,
retain the earliest verified own-host time, and bind link aliases only through
verified own-host context or their own authenticated ingress. Alias collisions
with another lineage refuse. A changed path root cannot create a new counter.

Keep the existing conversation defaults: 20 messages and 60 minutes, or the
person's configured narrower limits. The next charge above the message ceiling,
or age strictly greater than the configured duration, gives `conversation-budget`.
Keep section 7.5's half-default **per-link rates** separately; that is not a
permission to reset a conversation, nor a new half-size conversation default.
Workflow budgets and all authorization gates apply alongside these limits.

Journal accounting, dispositions, aliases and exhausted markers before effect.
Retain compact tag-hash/lineage/time/count tombstones for the LIFE of every
associated live link, even after all sessions end; tag reuse cannot get a fresh
budget. Reclaim only after all associated links are permanently tombstoned AND
no running/resumable session carries the lineage. Evidence may expire sooner.
Bound new aliases/records per link: technical starting limit 1,024 tag aliases,
counting inbound and outbound aliases against their actual link. Egress from L1
to L2 consumes L2 quota only after ordinary egress authorization; arrival on L1
alone consumes nothing on L2. A quota hit refuses new records on that link only,
not existing admitted requests or other links with available quota.
Also bound compacted profile-journal storage at 64 MiB, including retained
evidence/dispositions; genuinely full/unreadable storage, clock rollback
or lost association fails closed, never evicts a spent record. B2 must define
compaction/recovery and test these proposed bounds before effect wiring.
Quota exhaustion is operator-visible, never silent. An honest long-lived link
can eventually exhaust its alias quota: intentional fail-closed tradeoff for
exact replay retention, not unlimited service. Only the person's separately
consented new link can renew that namespace; no automatic rollover or removal.
Restart/resume does not establish person input.

Actual person input may start a new local root/tag for that session, never clear
taint or erase another session's old association. Tool/permission approvals,
connector input, schedules, remote agent replies and host restarts cannot reset.

**Residual:** counters are authoritative per host, not a distributed account-wide
total; fan-out across hosts remains bounded per host plus rates/workflow caps.
A malicious peer can mint unrelated tags; link/origin rates and consent still
bound it, not a claim that the receiving host can prove the peer's person input.
The three-session depth rule bounds each locally verified path after a link
boundary; it does not reconstruct the peer's hidden history or a global union.

## 3. Local hops produce ordinary signed internal envelopes

**Decision:** use the existing host-signing/envelope machinery for local agent
replies and launches, retaining an internal signed envelope even though no relay
frame is sent. Reject the alternative of accepting an unrecorded same-host hop
on a bare signature: it cannot bind the predecessor, destination or launch.
This is full host-signing AP5 evidence, not AP5-lite or a pairwise-MAC exception.

Authenticate the caller and run normal local policy/input checks first. Bind
the exact command, principal, target session/instance, root, time, provenance and
data hash in the envelope. Use ONE request-keyed admission journal, not independent
evidence/budget stores: after initial step-11 policy/input checks, commit the
reservation, exact evidence and prepared marker together. Before effect, recheck
input/instance and durably mark admitted. The target's driver records the hash
only for the admitted agent-driven turn. Refused operations do not become hops;
a prepared but unused envelope is not evidence that a session was driven.

B2 owns that transaction/state machine; L1 supplies evidence via its interface.
A crash before prepared commits permits no effect; a prepared-only request can
release its reservation only with proof no effect began. After admitted, retain
the charge and uncertainty until exact disposition is known; never auto-replay.
A final pre-effect guard refusal records cancelled and releases the reservation
only if no effect was possible. Retrieval requires the retained driven-session
binding, not merely a prepared/admitted marker. I1 tests every crash boundary.

The HOST pins the current turn's exact consumed-input request, predecessor and
lineage in that same journal record; an agent never chooses from queued or older
inputs. Ambiguous current-driver evidence refuses outbound signing. A crash
after admitted/effect-possible but before confirmed driver binding retains the
charge and uncertainty, serves no usable hop and refuses continuation until
the exact binding is recovered; it cannot infer a person turn or fresh root.

For a local launch, retain the host-signed `launch.result` for the exact request,
new session and instance. The child's first outbound envelope cites the launch
hash; signature alone or a result for another instance never suffices.
An uncertain launch stays uncertain; this design authorizes no retry.

For A(H1) -> B(H1) -> C(H2), H1 retains the local A -> B envelope. B's outgoing
envelope cites its hash. H2's `agent.chainLink` request to H1 presents B's signed
citing envelope; H1 can return A -> B's signed bytes, without its payload.
The same retrieval works for a locally launched B with the launch result.

Keep [section 4.6's retrieval gates and bounds](agent-principals.md#46-how-it-rides-the-relay):
own-account enforce-mode active/fresh host channels only, never guest/link,
client, connector or agent callers; a verifying server-issued `citing` envelope
whose `prev` equals the requested hash; at most `conversationMessages` links
and five seconds per fetch. Missing, unadmitted, wrong-root, wrong-target,
wrong-instance or unverifiable evidence refuses.

Historical evidence uses a distinct verification path: verify exact bytes,
signature, signer/roster binding, retained authenticated admission and path
identity, including that it passed lifetime checks at original admission.
Do not reapply today's 120-second delivery expiry to a retained earlier hop.
Do not turn historical verification into permission to deliver that hop again.
Current commands still undergo present lifetime, replay, freshness and policy
checks. No generic "ignore expiry" switch is allowed on delivery verification.

## 4. Compatibility, refusals and connector answers

Introduce proposed, versioned full-chain/federation capabilities only after
strict canonical codecs, bounded storage, retrieval and effect gates ship.
Older peers refuse unsupported full shapes; ingress likewise refuses a peer
without the capability, never treating its fresh per-message roots as full-chain
federation. Never drop `machine`, `peerRoot`, lineage, anchor or local-hop evidence
to get a message through. Update shared exact-field
and size vectors; preserve the 2 KiB envelope/48 KiB message ceilings.
No new feature is advertised while its verifier/accounting implementation is absent.

Return the existing code with plain, non-disclosing text; audit the specific
internal cause without message text, tokens or peer/local session inventories:

| Code | Agent-visible text |
| --- | --- |
| `chain-unverifiable` | "The message's conversation chain could not be verified. Nothing was delivered; restore the chain evidence before sending again." |
| `chain-too-deep` | "This agent conversation has reached its session limit. A person must start a new conversation to reach another session." |
| `conversation-budget` (spent/aged) | "This agent conversation has exhausted its message or time budget. A person must reply to start a new conversation." |
| `conversation-budget` (accounting unavailable) | "Conversation accounting is unavailable. No effect was admitted; the host's accounting state must recover before another send." |
| `federation-unsupported` | "This peer does not support the required federation chain contract. No cross-account message was sent." |
| `rate-limited` | "Agent messages are rate-limited. Wait for the reported retryAfter before another permitted send." |

Use `chain-unverifiable` for missing/wrong anchors, local evidence or link-context
proof; `conversation-budget` for unavailable accounting, not success-shaped
defaults. Nothing here permits automatic retry, link/credential repair or asking
the owner from a worker. Preserve existing uncertainty/outcome semantics:
once an effect may have been admitted, never claim "nothing was delivered."
The first refusal text applies only to a pre-effect chain-verification refusal.

[Q26](agent-principals.md#12-open-questions-for-the-owner) remains OPEN; no connector
form-answer capability is introduced. If separately approved later, a connector's
answer to an `ask_user` form is automation input, not person input: retain root,
time, counters and external/automation taint. Approvals and folder trust remain
person-only, and no API principal can self-assert person attribution.

## 5. Buildable slices and acceptance

Estimates include code, focused tests/vectors and docs, measured as additions
plus deletions against the actual merge base. Each runtime cut targets the
sensitive 400 WHOLE soft band (460 hard); reslice before crossing the soft target.
These are planning bands, not writer custody, implementation or rollout grants.

| Slice | Files/seam (new files are proposed) | WHOLE band | Prerequisite / tests that fail without the cut |
| --- | --- | --- | --- |
| A1: strict anchor/lineage/link codec | `src/AgentBridge.AgentEnvelope/EnvelopeBody.cs`; envelope tests/vectors | 260-380 | D1 and full-chain version agreed; UUID/tag grammar, exact link-only egress/return shapes, discriminator and bounds; reject ordinary roots with target.link, missing machine/tag/lineage, both prev+anchor, root mismatch and legacy peer downgrade |
| A2: seeded bounded walker | Proposed Host `AgentChainWalker.cs` and focused Host tests | 260-380 | A1 plus roster/link-state producer custody; peer -> R -> S passes, S -> X refuses, dropped peer/wrong link/machine/expose fails; removed cached middle signer refuses; tuple dedup preserves different machines |
| B1: lineage/tag model | Proposed Host `FederationConversation.cs`; conversation-test companion | 240-370 | A1; E1/E2 share accounting, same-link and L1 -> L2 -> L1 returns reuse existing tag, cross-link aliases retain lineage/time/floor, unsolicited tags cannot join lineages, peer time/count cannot reset |
| B2: durable request admission | Proposed Host `FederationConversationJournal.cs` and fake-clock/store tests | 280-390 | B1 plus durable replay/effect-journal owner; 21st charge/age over 60 minutes refuse, retry charges once, last slots serialize, tag reuse after end stays spent, per-link quota isolates, crash/rollback/lost state fails closed |
| L1: retained local evidence | Proposed Host `AgentChainEvidence.cs`; focused envelope/Host tests | 260-380 | A1, B2 journal interface and signer seams; A(H1) -> B(H1) -> C(H2) walks, launch binds exact child, prepared-only cannot drive; historical expiry does not permit replay |
| I1: own-host composition | Host local send/launch and host-channel producers, assigned before editing | 280-390 | A2, B2, L1; transactional evidence/budget before effect, disclosure and chainLink gate negatives, target-instance change refuses; integration uses fakes, not live hosts |
| F1: federation composition | Future link ingress/egress producers, assigned after full federation prerequisites | 280-390 | I1 plus live-link/freshness/consent implementation; anchor/tag propagate across own hosts, repeated return does not renew time, revocation refuses cached anchor, old peers fail closed |
| D1: canonical reconciliation | `docs/design/agent-principals.md` sections 4.3/4.6/4.7/5.4/7.5 and AP5 criteria | 140-240 | After this design; reconcile field sets, accounting/lineage, local-hop retention and historical verification; include changed examples/links, not the whole existing file; prerequisite to A1 implementation |

If any composition cut cannot include its producer, focused tests and refusal
surface below the band, split by producer before implementation; keep capability
advertisement off until the complete chain is verified. No partial enablement.
Connector reset handling belongs to any future Q26 answer implementation's own
focused tests, not a connector permission change in these slices.

Acceptance requires the positive/negative cases above and preservation of existing
local conversation, replay, protected-input, person-only approval/trust and taint
tests. This design's validation is Markdown links/anchors plus local diff checks;
it is not runtime, independent-receipt, hosted-CI or deployment evidence.
