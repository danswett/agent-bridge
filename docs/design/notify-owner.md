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
validated GitHub issue/PR URL, never an arbitrary navigation target.
Reject unknown fields, malformed IDs/URLs, control characters, blank summaries
and invalid UTF-8. The summary is at most 1,024 UTF-8 bytes and the whole request
at most 4,096 bytes. Reject, never truncate, oversized input.
The host supplies the brand/title and labels the source as a fleet agent.

The owner is always the authenticated caller's own account. The caller cannot
name an owner, address, endpoint, device, client kind, urgency, TTL or sound.
The host resolves that account's explicitly opted-in, trusted owner devices
for **both app and PWA**, using the existing notification-policy selections.
The page kind is a separately approved extension to those selections: neither
an existing Questions tick nor a stored push endpoint silently opts into it.
Revoked, wrong-account, legacy/unsupported and opted-out devices never receive
a page. Recipient identities/endpoints are not returned to the caller.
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
Definite refusals include `callerNotAuthorized`, `disabled`, `policyUnavailable`,
`badPayload`, `payloadTooLarge`, `noSubscribedClient`, `unsupportedClient`,
`rateLimited`, `requestConflict`, `storeFull`, `auditUnavailable`,
`deliveryUnavailable`, `expired` and `deviceRevoked`.

Proposed CLI exits: 0 only when both kinds are fully delivered; 6 when at least
one kind is queued and neither kind is refused; 4 for any definite refusal,
including partial delivery; 2 for an unconfirmed transport outcome.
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

Proposed limits are one admitted page per role seat per 60 seconds and five
per account in a rolling ten-minute window, shared across all hosts and
successors. One request fans out at most 16 opted-in devices total across
both kinds; excess or incomplete selection refuses rather than dropping
recipients. Each queued page expires after ten minutes.
Ordinary question/approval notifications keep their existing budget and
priority; page traffic must not consume their reserved delivery capacity.

Atomically reserve the account and seat budgets with the request record
before sending anything. A refusal consumes no page allowance; an admitted
request consumes one even if a downstream delivery later fails.
Ingress refusals are independently bounded so a caller cannot fill queues
or grow audit storage indefinitely. Rate-limit responses carry a retry-after
duration, but the agent may not automatically escalate or repeatedly retry.

Deduplicate by account, originating seat and request ID for 30 days. Replaying
the same authorized request with identical content returns its existing
results, consumes no additional budget and sends nothing again.
Reusing its ID with different content refuses `requestConflict`.
Retain at most 4,096 request records per account; refuse `storeFull` while
unexpired records occupy that cap, never evict dedupe evidence to admit work.
Store a keyed request digest for comparison, not a plaintext summary or an
unkeyed digest of potentially sensitive low-entropy text.

Where it runs: any admitted host handles the command; a protected,
account-scoped service associated with the relay owns atomic limits, request
metadata, consent revisions and delivery intent. No named machine is its home.
That service and its authenticated persistence are **missing implementation**,
not a claim about today's in-memory relay push limiter.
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

## App, PWA and audit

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
until reconnection; the caller still sees queued, never delivered by inference.
Older clients are refused before dispatch, not given a fake question notice.
No question ID, approval buttons, answer action or automatic submission exists.
Both clients open only the account's fleet attention view on a tap, rechecking
the current account; a stale/offline/wrong-account tap performs no action.
Quiet hours and OS notification permission remain authoritative.

Append a body-free audit attempt before admission/effect and record admission,
each definite refusal and every client-kind transition. Record request ID,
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

1. **Wire and inert handler** (no effects). New `src\AgentBridge.Protocol\OwnerPage.cs`,
   `docs\protocol\owner-page.md`, `tests\AgentBridge.Protocol.Tests\OwnerPageTests.cs`.
   Pin strict sizes/unknown fields, both-kind results, unsupported versions and
   uncertainty; no capability is advertised. Subsequent slices depend on this.
2. **Admission and revocation** (depends on 1 and approved authority).
   New `src\AgentBridge.Host\Fleet\OwnerPageAdmission.cs`,
   `tests\AgentBridge.Host.Tests\OwnerPageAdmissionTests.cs`; existing
   `src\AgentBridge.Host\LocalApi.cs`. Tests deny arbitrary/script callers,
   wrong accounts, missing/stale seat proof, revoked capability and kill state.
   Keep every request delivery-unavailable until service integration exists.
3. **Atomic account budgets and dedupe** (depends on 1).
   New `src\AgentBridge.Relay\OwnerPageLedger.cs`,
   `tests\AgentBridge.Transport.Tests\OwnerPageLedgerTests.cs`.
   Reuse `IRosterStore`/ETag CAS in a separate bounded page record namespace,
   never a session-fact ledger; pin concurrent hosts/last slot,
   restart, seat succession, expiry, content conflict and full-store refusal.
   No live relay or endpoint is activated.
4. **Consent projection and admission integration** (depends on 2 and 3).
   New `src\AgentBridge.Host\Fleet\OwnerPageSelection.cs`,
   `tests\AgentBridge.Host.Tests\OwnerPageSelectionTests.cs`; existing
   `src\AgentBridge.Host\PushStore.cs`. Pin both kinds, zero clients, opt-out,
   revoked peers, unsupported clients, incomplete selection and 16-device cap.
   Integrate only authenticated authority/consent, not display-role hints.
5. **Audit and bounded dispatch intent** (depends on 4).
   New `src\AgentBridge.Host\Fleet\OwnerPageDispatch.cs`,
   `tests\AgentBridge.Host.Tests\OwnerPageDispatchTests.cs`; existing
   `src\AgentBridge.Host\AgentAuditLog.cs`. Fake effects pin audit-before-send,
   no text/hash leakage, mid-flight revocation, expiry and origin-host loss.
6. **Native CLI and sender-scoped receipt read** (depends on 5).
   New `src\AgentBridge.Host\NotifyOwnerCommands.cs`,
   `tests\AgentBridge.Host.Tests\NotifyOwnerCommandTests.cs`; existing
   `src\AgentBridge.Host\Program.cs`, `src\AgentBridge.Host\LocalApi.cs`.
   Pin exit codes, both-kind partial results, bounded input, no blind retry
   and denied cross-sender receipt lookup. No wrapper or direct relay sender.
7. **App receiver and acknowledgement** (depends on 5).
   New `src\AgentBridge.App.Core\OwnerPagePresenter.cs`,
   `tests\AgentBridge.App.Tests\OwnerPageTests.cs`; existing
   `src\AgentBridge.App.Core\HostConnection.cs`, `src\AgentBridge.App\Toasts.cs`.
   Pin consent/capability, visible acknowledgement, dedupe, quiet behavior,
   app-offline expiry and account-fenced navigation with no answer controls.
8. **PWA receiver and acknowledgement** (depends on 5).
   Existing `pwa\js\push.js`, `pwa\sw.js`, `pwa\test\unit\push.test.mjs`;
   new `pwa\js\owner-page.js`, `pwa\test\unit\owner-page.test.mjs`.
   Pin page kind, dedupe, post-display acknowledgement, reconnect/account
   boundaries, legacy refusal and harmless taps; Web Push 2xx stays queued.
9. **App consent controls** (depends on 4 and 7).
   New `src\AgentBridge.App.Core\OwnerPageSettings.cs`, its focused app tests,
   and the existing app settings view. Pin person-only consent changes,
   default OFF, account transitions and no automatic opt-in from Questions.
10. **PWA consent controls** (depends on 4 and 8).
    Extend `pwa\js\owner-page.js`, its unit tests and the existing settings view.
    Pin authenticated person-only consent, default OFF, revocation,
    subscription renewal and no change to existing session notification filters.
11. **End-to-end integration** (depends on 6-10).
   Existing `src\AgentBridge.Host\Program.cs`; new
   `tests\AgentBridge.Host.Tests\OwnerPageFlowTests.cs`.
   Only then advertise support behind the approved default-OFF page policy.
   Fake app/PWA flow tests prove both-kind delivery, no-client/refusal paths,
   partial delivery, outages, revocation and no duplicate effect on replay.
12. **Qualification and downstream handoff** (depends on 11 and recorded approval).
    Update this doc and `docs\parity-checklist.md`; extend
    `tests\AgentBridge.Host.Tests\OwnerPageFlowTests.cs` only for uncovered
    boundaries. Real display/background evidence runs on disposable Azure VMs,
    never live bridge machines; no stress tests or test-agent launches here.
    Keep [the native-page consumer](https://github.com/danswett/slipgates-fleet/issues/197)
    N1 blocked until app AND PWA results are proved. Its HA notification and N2
    remain unchanged; this design PR closes neither implementation issue.
