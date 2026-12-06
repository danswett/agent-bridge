# Beta cohort: private invitations and account presentation

Status: **proposal only; no implementation, invitations or changed defaults**.
Part of [the cohort issue](https://github.com/danswett/agent-bridge/issues/743)
and [dogfood readiness](https://github.com/danswett/agent-bridge/issues/747).
This is the cohort design, not a replacement release-channel or privacy design.

## Existing decisions and boundaries

The cohort issue requires an owner-set, never-public list in the relay, a Beta
badge, accessible Send feedback entry points, a Beta default and a size cap.
Today any GitHub account can sign in; this proposal does not make ordinary
sign-in invitation-only or grant invited accounts additional machine authority.
The actual cohort, its size and invitation release remain owner choices.

[Release channels](https://github.com/danswett/agent-bridge/issues/451) remains
needs-owner. Its recorded direction is Dev and Beta, Beta for new installs,
same-byte promotion, architecture-specific feeds and no downgrade. Its corrected
[relay/channel boundary](https://github.com/danswett/agent-bridge/issues/451#issuecomment-6623722737)
keeps channel choice separate from relay sign-in. This proposal neither chooses
feed names, promotion gates or PWA origins nor moves an installed copy.
[Today's updater](../app-windows.md#updates-velopack-one-version-for-app-and-host)
still describes architecture channels, not a shipped cohort-aware Beta default.

The [beta guide](../beta-guide.md) retains invitation, real-report and optional
diagnostics holds. Its invited-adult/US scope is not permission to collect a date
of birth, identity documents, location or IP-derived eligibility.
[Optional diagnostics](../design.md#510-observability-required-decided-2026-10-27)
remain off by default worldwide, independent of enrollment.
[Product-only beta exit](https://github.com/danswett/agent-bridge/issues/4859)
and the [portable-fleet contract](beta-p0-portable-fleet.md) remain separate
acceptance work. A badge, successful sign-in or this document satisfies none of
those gates. Tester setup must not depend on the private fleet repository.

## 1. Who holds the list and where it lives

The owner holds invitation authority. Engineering proposes a private,
service-owned cohort store behind the relay, with an operator interface in the
installed product. It is not a public GitHub issue, repository file, release
asset, client-bundled list, roster field or named machine's spreadsheet.
No agent, tester or ordinary signed-in account can add itself or another account.
Delegating operator access would need a separate owner decision.

Proposed authority root: one operator numeric GitHub account ID in protected
service configuration, not a client role flag or the tester list. The relay
verifies the authenticated subject against that ID for every operator request.
Operator replacement/revocation is a separately authorized service operation,
never available through self-enrollment; invalidate old operator sessions.
Hide operator controls from nonoperators and enforce refusal on the service.
Account authentication alone does not prove a person initiated a request:
the confirmation-proof/admission mechanism remains an explicit open contract.
Slices 3-4 cannot start until that mechanism and its agent-refusal tests are
accepted; a UI click or client-supplied person flag is not server-side proof.

Relay instances perform bounded lookups and validated writes. Durable state
lives in protected service storage; no instance or coordinator PC is its sole
home. When a node leaves, another reads the same committed revision. During
storage loss, self-status is unavailable and invitation changes refuse: a
missing store never becomes an empty valid list, automatic enrollment or a
successful write. Clients retain ordinary local functionality.

Before implementation, SRE and privacy review must name the actual storage,
regional/provider handling, effective service/operator readers and recovery
procedure. "Private" describes the access boundary, not anonymous data or a
guarantee that infrastructure administrators cannot access it.

## 2. Recognizing the tester with minimal information

Use the existing relay-authenticated numeric GitHub account ID as the membership
key. It is stable across login renames; display names, typed usernames, email
addresses and device names are not proof. Account IDs are personal identifiers,
even if hashed. Do not copy the GitHub token into the cohort store.

An active record needs only the account ID, enrollment time and record revision.
The bounded administrative audit records the operator identity, account ID,
request ID, action, time, revision and closed outcome; it holds no invitation
text, arbitrary notes or session content. Persist the request ID and pending
or terminal result atomically with the mutation, so an uncertain reply can be
reconciled without another effect. Retention and the maximum audit size are
proposed below, not established deletion guarantees.

The person signs in to Slipgates with their intended GitHub account first.
The operator verifies that account through an authenticated account-binding
flow before adding its ID, with the exact subject shown for confirmation.
A pasted login is only a lookup hint; a forwarded invitation or account ID is
not a bearer credential or self-enrollment mechanism. The precise verification
and operator-confirmation flow needs acceptance before its implementation.

Invitation delivery remains private person-to-person communication. If email
is necessary, keep that address and correspondence in the existing support
channel, not a second relay contact database; disclose that channel's existing
retention/provider limits from the beta guide. The operator confirms the
accepted participation scope privately without storing age or location evidence
here. No automated mail, public directory or bulk GitHub-profile scraping.

After verifying the existing account token, the relay derives the requested
subject from that token, never a client-supplied account parameter. It returns
only that account's active/inactive membership and revision, not other members,
the cohort count, operator audit or invitation contacts. Do not embed membership
as a durable claim in the existing long-lived account token.

Proposed client cache lifetime is at most five minutes, bound to the exact
account and relay sign-in. Expired, malformed or unavailable status is
**unknown**, visibly distinct from confirmed nonmembership. Account switch,
sign-out, relay change or cache reset discards the old membership immediately.
A revision is freshness information, not local authority to enroll.
Service writes use conditional revision checks, with bounded idempotency for
a repeated operator request. Unknown write outcomes require reconciliation
of that request, never an automatic new invitation.

## 3. Beta badge, feedback and first run

On confirmed active membership, Windows and the PWA show **Beta tester** in the
account area and a consistent, reachable **Send feedback** entry point from
normal screens. This is private account presentation, not a public profile
badge. It carries a text label and accessible name; color is not its only cue,
and it cannot cover an approval's wording or its warning.

Distinguish **Beta tester** (enrollment) from **Update channel: Beta** (the
installation's actual update source). Either can exist without the other.
Unknown membership shows an unavailable status rather than a current tester
badge; confirmed removal clears the badge. Existing generic feedback access
is not removed from nonmembers.

Send feedback uses the existing preview and explicit send flow, never automatic
attachments or a new collection path. While real-report submission is held,
the entry point explains that hold and the existing email support alternative;
it does not enable a held upload endpoint. Membership cannot waive redaction,
preview, encryption, privacy review or separate upload authorization.

This proposal interprets the cohort issue's first-run "F5" opt-in as the existing
optional-diagnostics choice; confirmation is an owner question, not a settled
meaning or authority to enable fleet automation. When cleared, first run offers
**Not now** and **Allow diagnostics**, neither preselected, with the accepted
notice; Settings retains an off control. While held, explain unavailability and
leave collection and uploads off. Enrollment, invitation acceptance and feedback
do not consent to diagnostics. Refusal loses no normal functionality; withdrawal
stops collection/upload and removes unsent events under the existing design.
No account-ID-to-diagnostic-install-ID join is added by the cohort store.

## 4. Beta by default without changing an existing machine

Use the accepted channel implementation from the release-channel issue.
For a proven fresh install with no explicit channel preference, its recorded
Beta default applies; confirmed cohort membership also presents Beta as the
recommended choice. Enrollment is not the only route to that new-install
default, and unauthenticated setup need not invent membership.

An existing explicit Dev/Beta choice wins. Enrollment, removal, sign-out or
an account switch never silently changes it, installs a build, restarts the
host or changes the relay. A person may choose another supported channel
through the accepted local or signed-remote channel control. A remote command
still requires the target's existing device authorization and consent guards.
An existing unmarked Windows install on today's architecture channel is Dev
and stays there unless the person switches; absence of a new preference is not
fresh-install proof. The Beta recommendation is inert, dismissible presentation,
never an account-driven change of update source.

If Beta is unavailable or older than the installed version, show the condition,
retain the installed version and preserve the channel preference. Do not
downgrade, guess a feed, silently substitute Dev or claim a successful switch.
Installation repair/reinstall with retained settings is not proof of a fresh
install. Windows app and host must agree on the persisted choice; the PWA
reports its actual build/channel and a machine's choice separately.
No automatic PWA-origin/service-worker migration belongs to this proposal.

The cohort channel slice stays blocked on the accepted channel contract and
verified updater behavior. This document creates no release, promotion,
rollback, signing or installed-copy migration authority.

## 5. Privacy and abuse limits

Proposed initial bounds, subject to owner and technical/privacy acceptance:
100 active accounts, 64 KiB per stored cohort snapshot, at most 4,000 audit
records/1 MiB and seven days of terminal audit retention. Enforce count and
encoded byte limits before committing; duplicate IDs cannot consume extra slots.
At capacity refuse the add, never evict another tester. Reserve an audit slot
and its byte budget for removal of each active account; normal writes cannot
consume that reserve. Audit capacity therefore cannot block removal, while a
store/audit write failure still explicitly refuses rather than silently losing
evidence. At most 16 pending requests retain their reconciliation records,
counted inside these budgets; ageing never removes an unresolved request.
At that pending limit refuse new non-removal changes until reconciled.

Self-status has one bounded cache entry per authenticated account, not a list
loaded for each connection. Cap the shared lookup cache at 1,000 entries/256 KiB
with the same five-minute expiry, including nonmembers; cache eviction removes
only cached presentation, never durable membership. Quota tracking also needs
a bounded admission budget, not an unbounded table for every attempted account.
Proposed service limits are six uncached lookups
per account per minute and ten operator mutations per hour, additionally within
the relay's existing request/body/connection budgets. Shared service limits
must work across instances; restart is not a quota reset. No membership value
raises ordinary socket, blob, message or launch limits.
Charge each admitted request once, not each same-ID reconciliation. Seven days
at that mutation ceiling is 1,680 requests, below the audit count budget; byte
and unresolved-request limits still need explicit admission, not assumed space.

Refuse unauthenticated lookup, attempted enumeration, cross-account reads and
unverified operator changes. General refusal text and low-cardinality counters
must not reveal another person's membership. No account IDs, contacts or cohort
contents in ordinary logs, metrics, client diagnostics or public support reports.
The protected operator audit is a separate, explicitly disclosed record.

Removal promptly deletes active membership and invalidates it within the
accepted cache bound. It does not delete support mail, independent account
records or diagnostic events already received. Backup/provider retention and
access/correction/deletion procedures must be disclosed before invitations;
configured ageing is not proof of erasure from every copy. Do not silently
retain removed members in an unbounded tombstone list.

## 6. Verification before activation

Use synthetic accounts, contacts and store failures for focused tests. Never
copy the real invite list into a fixture, snapshot, PR, artifact or log.
Live install/update and cross-device acceptance require a separately authorized
disposable Azure-VM run, never experiments on live bridge machines.

- Store tests: invalid IDs, duplicates, unknown schema, oversize bytes, count
  boundary, concurrent revisions, audit failure, unavailable storage and node
  replacement, request reconciliation and removal at the audit reserve boundary.
  A failed or uncertain write never reports enrollment success.
- Identity tests: login rename, switched account/relay, forged membership
  fields, wrong/expired account token, cross-account lookup, forwarded invite,
  ordinary account and agent attempts to mutate membership.
- Privacy/limit tests: closed response fields, no enumeration, log/metric leak
  checks, bounded distributed quotas/cache/audit, removal and retained-copy
  disclosure. Over-cap adds preserve every existing active record.
- UI tests: active/inactive/unknown status, sign-out, removal and expiry,
  text/screen-reader/high-contrast badge, reachable feedback and held uploads.
  Badge state never changes approval content or authority.
- Channel tests: fresh versus repair/retained install, explicit preference,
  unmarked existing Dev install after enrollment,
  Windows x64/Arm64 isolation, unavailable/older feed, no downgrade and no
  change on enrollment/account switch. PWA build and remote-machine channel
  remain distinct; signed commands retain their authorization tests.
- Consent tests: held diagnostics, neither first-run option preselected,
  refusal without lost functionality, no collection/queue/upload while off,
  withdrawal and no retrospective upload after re-enabling.

Each implementation PR records its own focused evidence and actual dependencies.
Source merge and UI screenshots alone do not prove a cleared invitation build.

## 7. Proposed small buildable slices

Targets below include source, tests and documentation in WHOLE additions plus
deletions; each is below the 400-line soft cap, not a reserved allowance. Split
a slice further if its actual diff exceeds that target. Accept the affected
open questions first; ship inert where activation remains held.

1. **Private record/store core** (target 280): strict bounded records, revision
   and store-failure tests. Needs accepted storage, bounds and audit handling.
2. **Self-status service** (target 240): existing account-token validation,
   self-only response and distributed lookup quota tests. Needs slice 1.
3. **Operator mutation core** (target 300): owner-only admission, revision and
   idempotency checks, bounded audit and negative tests. Needs slice 1 and the
   accepted operator proof/confirmation contract; exposes no general admin API.
4. **Person operator interface** (target 260): verified account selection,
   confirmation, removal and uncertain-write reconciliation. Needs slice 3.
   Not a script, automatic mailer or agent tool.
5. **Host/app membership state** (target 220): account-bound status/cache,
   expiry, sign-out and account-switch tests. Needs slice 2.
6. **Windows presentation** (target 220): accessible tester badge and existing
   feedback entry/hold handling. Needs slice 5; enables no uploads.
7. **PWA presentation** (target 240): equivalent private badge, status expiry
   and existing feedback entry/hold handling. Needs slice 2.
8. **Channel integration** (target 280): consume the accepted updater choice,
   explain Beta recommendation and test preference/no-downgrade precedence.
   Needs slices 5-7 and the release-channel issue's accepted implementation.
9. **First-run and acceptance documentation** (target 200): existing diagnostics
   choice/hold copy, focused consent tests and the synthetic acceptance matrix.
   Needs slices 6-8 and the approved diagnostics notice; does not enable collection.

## 8. Owner questions, not decisions made here

1. Who is invited, how many, and when may invitations leave the current hold?
   Do the beta guide's existing participation conditions need an approved change?
2. Accept the proposed count/byte/audit/quota bounds and five-minute cache,
   or require different limits and a faster revocation contract?
3. Accept a person-only installed operator interface and authenticated account
   binding, with no delegated operators, self-enrollment or automated invitations?
   Name the protected operator identity, replacement/revocation authority and
   server-verifiable person-confirmation mechanism before slices 3-4 start.
4. Which private service storage, reader roles, retention/recovery and request
   procedures pass the technical and privacy gates? Who owns their operation?
5. What remains to accept in the release-channel issue before the cohort's
   channel integration can start? No feed, promotion or PWA-origin choice here.
6. Is **Beta tester** the desired enrollment wording, distinct from the actual
   build/update channel? Confirm feedback/diagnostics hold messaging without
   treating enrollment as consent or invitation release, and confirm whether
   the issue's "F5" first-run opt-in means the existing optional diagnostics.

Implementation and invitation release need explicit acceptance of their affected
questions and existing gates. This design PR is an earlier slice: the cohort and
dogfood/portable-fleet parent issues remain open.
