# Fleet notify-owner: proposed host contract and build slices

**Status: design proposal only.** Part of
[the owner-page prerequisite](https://github.com/danswett/agent-bridge/issues/3057)
and [the roster epic](https://github.com/danswett/agent-bridge/issues/5040).
This document ships no operation, permission, notification or setting.
The [client contract](client-protocol.md#decisions-and-open-questions) explicitly
parks owner paging. **CHANGE requiring owner approval before implementation or
enablement:** admit selected fleet roles to a new page kind and its opt-in
audience. The names, limits and admission policy below are proposals, not
previously approved decisions. Existing question, Done and host-gone behavior
remains unchanged; no agent may answer a trust or permission prompt.

## What exists, and what is missing

Source inventory: [main at 3b8d77fb](https://github.com/danswett/agent-bridge/commit/3b8d77fb1d3f04d26ca4fd7586a4e7ec016e75c9),
Dec 5, 2026 PT. Existing [notification policy](../protocol/v1-sessions.md#notification-class-913)
belongs to [the notification-policy issue](https://github.com/danswett/agent-bridge/issues/913);
this proposal does not reinterpret its session tiers.

| Built in that source snapshot | Missing for a callable owner page |
|---|---|
| Host `PushNotifier`, account-bound `PushStore`, subscription/filter operations and encrypted Web Push through relay `PushGateway` | Fleet-role admission, an owner-page operation, request-correlated results and account-wide page limits |
| Internal `NotifyWatch` builds a host-owned needs-you digest; `NotifyMachine` builds a silent management notice | Neither is a fleet-callable page or an app/PWA delivery receipt; do not expose or repurpose either |
| App `ToastPlanner` handles session-driven notices; PWA registrar and worker display encrypted pushes | A distinct page subscription, app page event/toast, safe page navigation and correlated acknowledgements |
| `AgentAuditLog` records attempts and refuses unauditable agent effects; local API classifies callers | A page-specific authorization fence and body-free audit for each client result |
| Roster field/consumer design defines scoped identity, freshness and role-seat bindings | Complete runtime authority/consent projection for this operation; display-role or name metadata alone is insufficient |

The prerequisite's one comment records an earlier host slice returning
`deliveryUnavailable` and a [delivery child](https://github.com/danswett/agent-bridge/issues/3080).
That historical parent is not present as a callable operation in this snapshot;
it is not a reusable source lease, approved design or end-to-end proof.
Build against current main and reconcile those existing issues rather than
opening duplicate implementation trackers.

The startup batched open-PR read covered roster, delivery and notify searches.
Roster and notify results were complete; delivery returned 50 of 66 matches.
No owner-page design was identified in that returned set or local docs/source;
this is not a claim that the unreturned delivery PRs were inspected.
Nearby [backlog visibility](https://github.com/danswett/agent-bridge/pull/4892),
[failure notices](https://github.com/danswett/agent-bridge/pull/4053) and
[busy-session delivery design](https://github.com/danswett/agent-bridge/pull/5462)
are separate work, not implementations of this prerequisite.

## One operation, one implied owner

Proposed local host operation: `fleet.notifyOwner`; native host CLI:
`notify-owner`. Both use the same handler and result, with version 1.
These are future names, not commands available today. There is no new public
HTTP page endpoint, PWA-only sender or script wrapper.

The caller supplies a fresh request UUID, a closed event reason, an optional
repo-qualified issue/PR reference and bounded plain-text summary. Proposed
reasons are `fleetBlocked` and `fleetFailure`; routine progress, completion,
CI status and capacity warnings are not page reasons. A reference is a
validated GitHub issue/PR URL in the caller capability's person-approved repo
allowlist, never an arbitrary navigation target. Show summaries as untrusted
plain text, not Markdown, commands, links or words attributed to the person.
Reject unknown fields, malformed IDs/URLs, blank summaries, invalid UTF-8
and all control characters. Also reject any summary for which
`ShownText.HasHidden` (`src\AgentBridge.Protocol\ShownText.cs`) is true,
including Unicode Format/default-ignorable characters such as U+202E and U+200B.
Do not strip, normalize or escape such input into acceptance.
The summary is at most 1,024 UTF-8 bytes and the whole request at most
4,096 bytes. Reject, never truncate, oversized input.
The host supplies the brand/title and labels the source as a fleet agent.

The owner is always the authenticated caller's own account. The caller cannot
name an owner, address, endpoint, device, client kind, urgency, TTL or sound.
The host resolves that account's explicitly opted-in, trusted owner devices
for **both app and PWA**, using the existing notification-policy selections.
The page kind is a separately approved extension to those selections: neither
an existing Questions tick nor a stored push endpoint silently opts into it.
Revoked, wrong-account and opted-out devices never receive a page. An opted-in
device that loses page support remains selected but is refused, not silently
dropped. Recipient identities/endpoints are not returned to the caller.
If selection is incomplete or cannot be verified, refuse before any dispatch.

Every request has an app result and a PWA result, including when one kind has
no clients. Each kind reports `delivered`, `queued` or `refused`, a stable
reason, and counts of selected, delivered, queued and refused devices.
Counts include the complete selected set and disclose no device names.
No selected client of a kind means `refused: noSubscribedClient`; it does not
prevent a separately authorized other kind receiving the page.
Within a kind, any refused device makes the summary refused, otherwise any
queued device makes it queued, otherwise all selected devices are delivered.
Mixed results retain all counts: a refusal never implies no other device saw it.

`delivered` requires a request-correlated acknowledgement that the intended
client committed the page to its visible notification surface. It is not
proof the person read it or that the OS interrupted them. A Web Push 2xx,
relay acceptance or successful channel write is not delivered.
`queued` requires a committed, bounded delivery record with an expiry and
known recipient binding. Never report queued merely because a task started.
Pre-dispatch refusals include `callerNotAuthorized`, `disabled`, `policyUnavailable`,
`badPayload`, `payloadTooLarge`, `noSubscribedClient`, `unsupportedClient`,
`rateLimited`, `requestConflict`, `storeFull`, `auditUnavailable`,
`deliveryUnavailable`, `expired` and `deviceRevoked`.
After possible dispatch, expiry without a display acknowledgement becomes
terminal `refused: expiredUnconfirmed` with `uncertain: true`: no further
delivery is attempted, but the page may have been shown. Revocation, audit
failure or origin loss after possible dispatch preserves that same uncertainty.
Expiry ends delivery work, not the 30-day receipt/dedupe retention.

Proposed CLI exits, evaluated in this order: 2 for any delivery or transport
uncertainty; 4 for a definite refusal on any selected device or no selected
devices at all; 6 when any selected device is queued; otherwise 0.
A known-empty client kind still reports `refused: noSubscribedClient`, but
does not turn successful delivery to the other kind into a command failure.
The result states whether both kinds had recipients; one-kind coverage is
never proof that N1's app AND PWA implementation/qualification is complete.
The JSON result always preserves both kinds and partial counts when known.
After an uncertain exchange, return an explicit uncertainty envelope with
the request ID and any last confirmed results, never invented per-kind results.
Neither exit 6 nor exit 2 licenses a resend with a new ID.
A sender-scoped `fleet.notifyOwner.receipt` read, also exposed by the native CLI,
returns the committed request's latest results without dispatching it again.

## Who may call, and the effect fence

Proposed initial callers are live coordinator, Engineering, Quality and SRE
role-seat holders with a **separately person-approved page capability**.
Builders, reviewers, helpers, arbitrary sessions and script credentials are
denied. Read, reply or launch scope does not imply page scope.
Role names, workspace titles, a launch packet, a shared login and a roster
display field cannot confer it. This document creates no grant; issuance,
revocation and the role-class allowlist require the recorded approval above.
Person clients receive pages and configure consent; they are not an alternate
unrestricted page sender.

The local connection must pass existing caller classification and agent
authentication, then prove the live session/process activation, account,
role-seat epoch and page capability through the authoritative command gate.
Use [the roster contract](roster-contract.md#authority-and-boundaries) for
identity/freshness facts; never repair missing facts with HA sensors, launch
ledgers, status files or name guessing. A roster claim is not a grant.
An unsupported, stale, conflicting or missing binding is a refusal.

Check caller/capability revocation, account-wide kill state and recipient trust
and consent at admission and immediately before each dispatch. A successor
does not inherit an old activation's in-flight command authority.
Revocation discards unsent work; it cannot recall an already shown notice.
An uncertain pre-effect authorization path sends nothing.
An uncertain post-effect delivery is retained as uncertain, not treated as a
safe failure to retry. Never fall back to HA or another account.

## Rate limits, abuse and retained state

Proposed limits are one admitted page per role seat per 60 seconds, 20 per
seat per rolling 24 hours, five per account per rolling ten minutes, and 120
per account per rolling 24 hours, shared across hosts and successors.
Each reason may spend at most three of the five ten-minute account slots;
one seat may spend at most two, preserving capacity for another seat/reason.
One request fans out at most 16 opted-in devices total across
both kinds; excess or incomplete selection refuses rather than dropping
recipients. Each queued page expires after ten minutes.
Ordinary question/approval notifications keep their existing budget and
priority; page traffic must not consume their reserved delivery capacity.

Atomically reserve the account and seat budgets with the request record
before sending anything. A refusal consumes no page allowance; an admitted
request consumes one even if a downstream delivery later fails.
The existing transport ingress limits still apply; an authenticated seat is
additionally limited to 20 calls per minute including refusals. Unauthenticated
calls create no page records or delivery work. Every refusal is audited under
the existing bounded audit retention, or explicitly reports audit failure.
Rate-limit responses carry a retry-after
duration, but the agent may not automatically escalate or repeatedly retry.

Deduplicate by account, originating seat and request ID for 30 days. Replaying
the same authorized request with identical content returns its existing
results, consumes no additional budget and sends nothing again.
Reusing its ID with different content refuses `requestConflict`.
Retain at most 4,096 admitted request records per account; the 120/day limit
permits at most 3,600 within 30 days, leaving recovery/expiry margin.
Refusals do not occupy those dedupe slots. Refuse `storeFull` while
unexpired records occupy that cap, never evict dedupe evidence to admit work.
Store a keyed request digest for comparison, not a plaintext summary or an
unkeyed digest of potentially sensitive low-entropy text.

Where it runs: any admitted host handles the command; a protected,
account-scoped service associated with the relay owns atomic limits, request
metadata, consent revisions and delivery intent. No named machine is its home.
That service and its authenticated persistence are **missing implementation**,
not a claim about today's in-memory relay push limiter or per-host PushStore.
Its device registry is account-wide: clients publish person-approved consent,
kind, capability and current recipient delivery bindings through authenticated
registration. A host reads the complete revisioned account selection, never
substitutes only its own PushStore subscribers, and re-fences before sending.
Consent state is not a second session-fact roster.
The relay sees bounded routing/receipt metadata, never plaintext page content.
Use existing end-to-end channel and Web Push encryption; do not introduce a
home-grown account encryption scheme.

Queued payloads remain encrypted to their intended recipient in bounded,
protected delivery storage. Connection-bound channel ciphertext cannot be
replayed over a replacement connection. If its originating host leaves and
no existing format permits safe recipient-bound recovery, settle that leg as
`deliveryUnavailable`, preserve possible-dispatch uncertainty and never
blindly recreate the page. Other live admitted hosts can accept new requests;
the account budgets and dedupe records survive host/relay worker replacement.
A service outage or unverifiable recovery refuses new admission.
Expiry is processed by the account service even when the origin is gone.

Proposed persistence is a dedicated transactional page store, not a large
`IRosterStore` document. A per-account partition atomically commits budget
reservations, the unique request intent and its audit transition; per-request
records and bounded consent records have explicit byte/count limits.
Reuse existing managed-identity/storage patterns, not credentials or container
permissions. An Azure Table adapter and its person-applied infrastructure are
separate build slices. Oversized, corrupt, missing required or unreadable
records refuse admission; never decode them as an empty ledger. Receipt and
expiry transitions use compare-and-set revisions and durable audit.
Proposed store bounds: 64 KiB account budget record with at most 64 active
seats, 16 KiB request metadata, 4 KiB per consent record, and 8 KiB per
recipient envelope. Retire spent seat counters only after their windows expire;
unknown/full seat coverage refuses. Keep envelopes separate from metadata and
remove them at expiry; no more than five queued requests per account.
These whole-record bounds do not waive Azure Table's per-property limits.

## App, PWA and audit

Both clients revalidate summaries before any display or display acknowledgement:
reject all controls plus the host-equivalent hidden-text predicate
(app `HiddenText.HasHidden`, PWA `hasHidden` in `pwa\js\hidden-text.js`).
Reuse those helpers and shared rejection vectors rather than new Unicode lists.
Invalid summaries produce `refused: badPayload` and no display acknowledgement;
never sanitize them into a successful page.

The app advertises page support and registers consent over its authenticated
channel. A dedicated page event reaches its page presenter and Windows toast
sink; a foreground view may show the same page without a second toast.
App closed/offline with no admitted background receiver is refused or queued
only while a real ten-minute delivery record exists. A future native push
path is separate work, not an assumed capability.

The PWA advertises support when registering its Web Push subscription.
The host builds a distinct, versioned page notice and encrypts it using the
existing Web Push path. The service worker validates the kind/binding,
shows it and records a bounded acknowledgement for authenticated return.
A worker that cannot authenticate immediately retains its acknowledgement
until reconnection; before expiry the caller sees queued, never delivered by
inference. After expiry it sees `expiredUnconfirmed` and the uncertain exit.
Older clients are refused before dispatch, not given a fake question notice.
No question ID, approval buttons, answer action or automatic submission exists.
Both clients open only the account's fleet attention view on a tap, rechecking
the current account; a stale/offline/wrong-account tap performs no action.
Quiet hours and OS notification permission remain authoritative.

The originating host appends a body-free audit attempt before admission/effect
and records its own observed refusals and dispatch outcomes. The account
service transactionally audits admission and every client-kind transition,
including ack, expiry and revocation after the origin host leaves.
Both retain correlated request IDs, never claim one host observed all events.
Record request ID,
authenticated agent attribution, role/capability revision, policy revision,
client kind, counts, timestamps and closed reason codes. Never log summaries,
endpoints, credentials, arbitrary references or raw error text.
Apply existing protected audit retention; pass no summary into its text-hash
argument. Unknown callers are recorded as unknown, never as the person.
An audit-write failure refuses further effects and emits the existing sanitized
diagnostic. After a possible dispatch, preserve its prior intent and report
uncertainty rather than returning an unaudited success.
Receipt reads require the same originating caller binding; other agents
cannot enumerate pages. The person may inspect through approved account UI.

## Small implementation slices

All paths below are repository-relative; new paths are proposed. Each slice
targets **at most 350 WHOLE lines**, including tests/docs, against its actual
base, leaving margin below 400. Split further before publication if measured
size exceeds that reservation. No slice enables paging while its dependencies
or the approval above are missing. Reuse existing issues, helpers and tests.

1. **Wire contract** (no effects). New `src\AgentBridge.Protocol\OwnerPage.cs`,
   `docs\protocol\owner-page.md`, `tests\AgentBridge.Protocol.Tests\OwnerPageTests.cs`.
   Pin sizes, closed fields, per-kind partial/empty results and uncertainty.
   Reuse `ShownText.HasHidden`; add shared summary vectors rejecting U+202E,
   U+200B, U+034F, controls and invalid encoding while allowing visible accents.
2. **Inert host admission** (1, approved authority). New
   `src\AgentBridge.Host\Fleet\OwnerPageAdmission.cs` and
   `tests\AgentBridge.Host.Tests\OwnerPageAdmissionTests.cs`;
   `src\AgentBridge.Host\LocalApi.cs`.
   Deny arbitrary/script callers, stale seats, wrong accounts and revocation.
3. **Transactional storage contract** (1). New
   `src\AgentBridge.Relay\IOwnerPageStore.cs` and
   `tests\AgentBridge.Transport.Tests\OwnerPageStoreTests.cs`.
   Fake-store tests pin atomic intent/budget/audit, CAS and corrupt/full reads.
4. **Durable store adapter** (3). New `src\AgentBridge.Relay\OwnerPageStore.cs`;
   update `src\AgentBridge.Relay\AgentBridge.Relay.csproj`; extend store tests.
   Pin transactions and per-property limits; integration evidence is CI-only,
   with two workers racing/restarting against the same disposable store.
5. **Store infrastructure** (4). New `infra\modules\owner-page-store.bicep`;
   update `infra\main.bicep` and the repo's infrastructure validation.
   Separate person-applied provisioning, private access/managed identity,
   default OFF, no shared roster-container permission changes.
6. **Account budgets/dedupe** (4). New `src\AgentBridge.Relay\OwnerPageLedger.cs`,
   `tests\AgentBridge.Transport.Tests\OwnerPageLedgerTests.cs`.
   Pin seat/reason reservations, 120/day, 30-day retention, ID conflicts,
   no refused-attempt records, last-slot races and persistent bounded counts.
7. **Account consent registry** (4). New `src\AgentBridge.Relay\OwnerPageDevices.cs`,
   `tests\AgentBridge.Transport.Tests\OwnerPageDeviceTests.cs`.
   Pin authenticated person registration, both kinds, revisions, opt-out,
   current delivery bindings, revoked peers and complete 16-device selection.
8. **Internal authenticated account operations** (6, 7). New
   `src\AgentBridge.Relay\OwnerPageIngress.cs`; existing
   `src\AgentBridge.Relay\RelayHub.cs`, `src\AgentBridge.Relay\RelayApp.cs`;
   new `tests\AgentBridge.Transport.Tests\OwnerPageIngressTests.cs`.
   Wire registration/admission/receipt/ack through existing authenticated
   transport, not a public page endpoint; no client-supplied account authority.
9. **Host selection and relay adapter** (2, 8). New
   `src\AgentBridge.Host\Fleet\OwnerPageSelection.cs`,
   `src\AgentBridge.Transport\OwnerPageClient.cs` and focused tests in
   `tests\AgentBridge.Host.Tests\OwnerPageSelectionTests.cs`.
   Pin account-wide versus host-local selection, revision gaps and revocation.
10. **Host audit and dispatch fence** (9). New
    `src\AgentBridge.Host\Fleet\OwnerPageDispatch.cs`,
    `tests\AgentBridge.Host.Tests\OwnerPageDispatchTests.cs`;
    `src\AgentBridge.Host\AgentAuditLog.cs`.
    Pin audit-before-effect, no summary/hash leakage and mid-dispatch revoke.
11. **Encrypted queue, acknowledgements and expiry** (8, 10). New
    `src\AgentBridge.Relay\OwnerPageDelivery.cs`,
    `tests\AgentBridge.Transport.Tests\OwnerPageDeliveryTests.cs`.
    Persist recipient-bound envelopes and CAS/audit outcomes; no replay of
    connection ciphertext. Tests pin missing/late ack, possible dispatch,
    expiry, origin loss and service-worker replacement without duplicate effect.
    Split queue and expiry/ack implementation further if measured over 350.
12. **Native CLI/receipt read** (10, 11). New
    `src\AgentBridge.Host\NotifyOwnerCommands.cs`,
    `tests\AgentBridge.Host.Tests\NotifyOwnerCommandTests.cs`;
    `src\AgentBridge.Host\Program.cs`, `src\AgentBridge.Host\LocalApi.cs`.
    Pin exits, partial/one-kind/uncertain results, no retry,
    bounded input and denied cross-sender receipts; no wrapper.
13. **App receiver** (11). New `src\AgentBridge.App.Core\OwnerPagePresenter.cs`,
    `tests\AgentBridge.App.Tests\OwnerPageTests.cs`; existing
    `src\AgentBridge.App.Core\HostConnection.cs`, `src\AgentBridge.App\Toasts.cs`.
    Pin matching summary validation/no display ack on refusal, display ack,
    dedupe, quiet/offline behavior and harmless account-bound taps.
14. **PWA display** (11). Existing `pwa\js\push.js`, `pwa\sw.js`;
    new `pwa\js\owner-page.js`, `pwa\test\unit\owner-page.test.mjs`.
    Pin distinct kind, capability, matching summary validation/no display ack
    on refusal, post-display ack creation and harmless taps.
15. **PWA ack return/recovery** (14, 8). Extend `pwa\js\owner-page.js`,
    `pwa\js\host-session.js`, `pwa\test\unit\owner-page.test.mjs`.
    Pin authenticated ack return, expiry, reconnect/account fences and
    queued versus expired-unconfirmed behavior; Web Push 2xx is never delivered.
16. **App consent UI** (7, 13). New `src\AgentBridge.App.Core\OwnerPageSettings.cs`;
    existing `src\AgentBridge.App\SettingsView.xaml`/`.xaml.cs`; extend app tests.
    Pin person-only default-OFF consent and no automatic Questions opt-in.
17. **PWA consent UI** (7, 15). Extend `pwa\js\owner-page.js`, its tests
    and `pwa\js\main.js`. Pin default OFF, person-only account registration,
    renewal/revocation and unchanged existing filters.
18. **Composition and integration** (5, 12-17). Existing
    `src\AgentBridge.Host\Program.cs`;
    new `tests\AgentBridge.Host.Tests\OwnerPageFlowTests.cs`.
    Only now advertise support behind the approved default-OFF policy.
    Use real page adapters with fake channels/storage, not fake page handlers;
    CI additionally proves the durable adapter. Pin app AND PWA delivery,
    partial/refused/uncertain outcomes, outages and no duplicate effect.
19. **Qualification/handoff** (18, recorded approval). Update this doc and
    `docs\parity-checklist.md`; real display/background evidence is separate
    disposable-Azure-VM work, never live bridge machines or stress tests here.
    Keep [the native-page consumer](https://github.com/danswett/slipgates-fleet/issues/197)
    N1 blocked until app AND PWA results are proved; HA notification and N2 stay.
    This design PR closes neither implementation issue.
