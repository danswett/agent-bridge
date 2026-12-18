# Feedback and optional diagnostics privacy design

Design note for [diagnostics and feedback privacy](https://github.com/danswett/agent-bridge/issues/732).
**Design requirements, not implementation, security clearance or deployed facts.**
Full diagnostics in a feedback report are allowed for the beta: a tester may choose them
for each report (owner rulings u65 and u66, under Eng's m266 and u65 conditions). Only the
separate automatic diagnostics service ([#741](https://github.com/danswett/agent-bridge/issues/741)),
which is not built, waits for its own clearance. Real-report processing runs for the beta by the
owner's Dec 14 ruling ([feedback-custody.md](feedback-custody.md)), not by clearance. The independent
security review required by that issue must precede further F3, F4 or F7 feature
work; merging this note or an author self-review does not satisfy that review.

## Boundaries and canonical contracts

There are three separate paths:

| Path | Disclosure and destination |
|---|---|
| Normal session delivery | The person's requested content travels to their paired endpoints through the [secure channel](design.md#53-the-secure-channel); it is not optional telemetry or a support report |
| Manual feedback | One explicitly reviewed report, sealed on the sending device to the feedback recipient public key, then uploaded as ciphertext to the private feedback store |
| Optional automatic diagnostics | Separately consented, content-free but pseudonymous events on the [optional diagnostics path](https://github.com/danswett/agent-bridge/issues/741), not the manual feedback envelope |

For optional diagnostics and support disclosure, prompts, code, session titles,
paths and transcripts stay on the person's machine unless that person explicitly
selects them for one supported report attachment after seeing them. This is not
a claim that normal encrypted delivery to the person's phone stays on one machine.
No feedback content, logs, attachments or tester identity belongs in this public
repository or its public issues.

The [Windows bundle](feedback-bundle.md), [sealed envelope](protocol/feedback-envelope.md),
[write-only upload](protocol/feedback.md), [inbox](feedback-inbox.md) and
[custody requirements](feedback-custody.md) own their respective formats and gates.
[Operation correlation](design/feedback-correlation.md) is a separate proposal,
not authority to add IDs, relay lookups or collection to those contracts.
The [beta guide's factual privacy notice](beta-guide.md#what-we-collect)
distinguishes reviewed deployment facts from unresolved controls. This note does
not replace that evidence or assert that all intended privacy properties ship.

## Manual report contents and bounds

Construct a versioned report from explicitly allowed fields, not by serializing
settings, exceptions, logs or arbitrary objects and then removing known secrets.
The following is the target content contract; existing sender behavior is
described separately below.

| Item | Allowed contents and maximum |
|---|---|
| Versions | Validated app/channel/OS-family/architecture/protocol versions and at most 20 host version records; no host names, addresses or device IDs |
| Agents | At most 20 supported agent-kind enums and validated versions; no executable paths, arguments or session names |
| Configuration | Reviewed setting-name enums and typed enum/boolean/bounded-number values only; never credentials, endpoints, roots, paths or an arbitrary string setting |
| Journal | At most 200 structured entries of at most 400 characters each: closed stage/outcome/reason codes, bounded durations/counts and validated component versions |
| Crash summary | At most five structured summaries of at most 8000 characters each; closed failure codes and reviewed numeric/enum fields, not raw dumps, stack text or exception messages. An automatic crash report (not these summaries) also carries at most 20 frame names: the metadata names of the app's own types and methods the error passed through, `[app]` for one of them whose name is withheld, and `[external]` for anything else; never a file, line, argument or message. Each is held to an identifier grammar and still checked for a credential-shaped value ([crash-reports.md](design/crash-reports.md)) |
| Note | Tester-authored text, at most 1000 characters, with residual-disclosure warning and final preview |
| Screenshot | One explicitly selected PNG, at most 1 MiB, shown before Send; never automatic capture |
| Session turns | Separate, initially unchecked selection of one locally named session; at most 20 turns of 2000 characters each, shown before Send |

Retain the current whole-plaintext bound of 2 MiB and ten-second gathering limit.
Attachments do not bypass either bound. No arbitrary file, archive, process dump,
directory scan, clipboard capture or collection from other sessions is admitted.
Adding a field or attachment kind requires schema, preview and privacy review.
Automatic fields never contain prompts, replies, commands, code, names, paths,
screen text/pixels, account/device/session IDs or hashes of those values.

**Current gap:** the documented Windows sender gathers redacted journal/crash
lines and accepts some redacted string settings. Pattern replacement cannot make
these fields a structural allowlist. Eng ruling m266 sets the default report's
log: the app.log lines from 60 s before to 10 s after the report (at most 200)
and the newest last-state line, every line masked with the m242 typed
placeholders, a log entry naming a credential masked in place, and nothing
sent if masking fails; crash records go as closed fields only (time, exception
type and code, the app's own frames). The off-by-default "Include
additional diagnostic data" choice adds a wider log, masked the same way (at
most 2000 lines and 256 KB), and up to 10 Windows Error Reporting records of
Slipgates' own programs as closed fields only (time, event type, program,
versions, fault module, exception code and offset; no paths, modules or UI
text), and up to 10 Application event-log entries about them as closed fields
only (time, provider, event id, program, versions, fault module, exception code,
offset and type; no paths, ids, messages or stacks), the last 200 lines
of the update log, masked like the wider log (at most 64 KB), and the host
log's state lines as fixed labels only (time, state, reconnect count, close code,
exception type; no accounts, devices, ids or messages). Their limits above do not approve their raw
contents. Replace them with reviewed typed projections and pin their absence of
private content, an open gap while real reports send for the beta; do not describe the current bundle
as meeting this target solely because it has a preview or a redactor.

### Validation and redaction

Validate field names, types, enum vocabularies, version grammar, encoding and
byte/count bounds before serialization. Unknown fields or versions, invalid
values and failed/timed-out validation refuse the prepared report with a fixed
error. An unavailable source is shown as unavailable, without its exception
text; do not silently substitute a successful-looking empty result.

Apply the shared redactor and final secret scan as defense in depth on every
textual surface and decoded nested representation, including notes and selected
turns. Refuse rather than send after a scan error. Never log the rejected bytes.
Do not treat matching known credential patterns as an exhaustive privacy test.
Images are not made safe by a text redactor: the person must inspect/remove the
selected image. Before preview, a bounded local decoder must flatten transparency
onto the displayed background and re-encode only visible pixels as PNG, stripping
metadata, ancillary chunks and trailing bytes. Seal that normalized image, not
the original. Specify reviewed dimension/pixel and decoding-resource limits
before admitting images; encoded byte size alone is insufficient. The worker
must also parse images with strict resource bounds in its isolated boundary.
Render non-printing, bidi and control characters visibly in textual previews,
without changing the confirmed underlying text. No hidden attachment bytes may
be added after review. These controls do not detect steganography or make a
person-selected image non-sensitive.
A report, note or attachment is not anonymous merely because
known tokens were removed. A detected credential blocks Send, not a bypassable
warning; the person must remove it and preview again.

## Consent, preview, sealing and upload

Manual feedback is independent of the diagnostics switch. Opening feedback is
not consent to send; neither a checked diagnostics switch nor a previous report
authorizes another report or attachment.

1. Gather only the bounded automatic projection and the person's selected items.
   Show every included category, omission and optional attachment. The local
   session label helps the person choose; it is not an exported field.
2. Show the exact redacted canonical text and render selected screenshots/turns.
   The person can remove attachments, edit the note or cancel. Explain the
   recipient, retention limits and residual disclosure before explicit Send.
3. Freeze and validate the reviewed bytes. An edit invalidates preparation and
   confirmation. Seal exactly those bytes; do not gather or insert fields after
   confirmation. Decrypted plaintext must equal the confirmed canonical preview.
4. Request a ticket for the exact padded envelope size, then PUT that envelope.
   Keep bearer URLs, tickets and authentication out of preview, content and logs.
   There is no plaintext, email, public-issue or alternate-key fallback.

Use the existing X25519/HKDF-SHA-256/AES-256-GCM envelope, fresh ephemeral
material and bundle ID, authenticated key ID and canonical padding. Do not
invent another cipher or envelope. The production public key is a reviewed
client constant, bound to the private key in the feedback team's isolated tool.
Only that worker holds the runtime private key; relay, clients and supervising
agents never receive it. Explicitly approved recovery custody, rotation, old-key
availability and revocation follow the custody document, not a sender-generated
key or staging fallback. Missing production key custody keeps sending unavailable. For the beta,
the owner's Dec 14 ruling (feedback-custody.md) lets sending use the compiled production key before
its custody evidence is recorded; encryption to that recipient is not privacy clearance. The custody
document records what that ruling changes and what it does not.

The relay sees an authenticated upload request, padded size and opaque envelope,
not report plaintext. Encryption does not make transport metadata anonymous.
Its feedback storage identity is create-only, with no read/list/delete, and
feedback storage is separate from ordinary transfer blobs. The worker alone
decrypts through its separately authorized access path and confirms the approved
private destination before processing/writing. Treat decrypted fields as
untrusted input; no execution, agent prompts or public rendering from them.
Keep the supervising agent limited to fixed outcome codes and counts.

Keep the reviewed report in memory only, clearing it on close/cancel. No offline
report queue or automatic retry. A lost PUT response is upload-unconfirmed, not
proof of failure; 409 proves only ticket use. A manual retry requires fresh
preparation, sealing, ticket and confirmation, with the uncertainty disclosed.
Upload confirmation is not proof of private filing or a support response.
Do not display a bearer URL as a report reference. A copyable nonsecret reference
and authenticated private deletion lookup remain gated future work under the
correlation/custody contracts; never guess one from a ticket or public issue.

## Optional diagnostics: the section 5.10 amendment

[Design section 5.10](design.md#510-observability-required-decided-2026-10-27)
already contains the opt-in amendment. This note adopts it without reinstating
the superseded default-on proposal:

- Worldwide opt-in, off by default, permanently; no regional shortcut or planned
  default-on revisit. First run offers **Not now** and **Allow diagnostics**,
  neither preselected. Declining changes no normal functionality.
- Settings exposes **Send optional diagnostics**, initially off. While off,
  collect, queue and upload no optional diagnostic events. Withdrawal stops
  collection/upload and deletes unsent events; re-consent uploads no off-period
  events. Already received data follows the disclosed expiry, not automatic
  erasure on withdrawal.
- A versioned event contains only event-type and finite stage/outcome/reason
  enums, validated app/host version and channel, bounded duration/count buckets,
  and, if independently reviewed, locally generated structural screen enums/
  buckets. Never arbitrary strings, exceptions/stacks, content, names, titles,
  paths, screenshots, IPs or geolocation.
- The random install ID exists only after consent, rotates at least every
  30 days and on reset/re-consent, and has no old-to-new mapping. Each diagnostic
  attempt gets an independent random ID. Neither derives from an account/device
  identity or content; neither is an aggregate metric label.
- A manually selected diagnostic attempt ID may join one report only after the
  person sees it in that report's preview and only if a diagnostic was recorded.
  Never add the install ID to manual feedback or claim the data is unjoinable.

The authorized private feedback tool may retrieve only that selected attempt's
allowlisted event, within an explicitly authorized report scope. It must not
return the install ID, related attempts or an installation history to support,
the report or its supervising agent. Possession of an attempt ID is not lookup
authority or proof of origin; forged, colliding or unbound events stay unverified
and cannot expand disclosure. Audit access with minimum restricted metadata
under its approved finite retention; no general cross-event search grant.

This tier uses a separate Application Insights health-event pipeline, not the
feedback key/store. It is pseudonymous personal data, not anonymous telemetry.
The relay remains blind to session/report content; that is not a claim that the
authorized diagnostics service cannot read its allowlisted events.

Finite event-size, queue-age/byte/count and daily-event caps, exact schema and
host/app consent propagation must be specified and independently reviewed before
implementation/upload admission; this note supplies no invented approved values.
No host or helper may collect under another component's assumed consent. The
implementation must demonstrate every participating producer and in-flight sender
honors withdrawal. Purely local bounded operation records are separate: no
telemetry install/diagnostic ID or later backfill from the off period.
An approved receiving boundary must enforce the same closed schema, types and
bounds before persistence, including suppression of SDK/provider auto-enrichment.
Client validation or a client-embedded ingestion credential is not authorization
or trustworthy provenance. Reject disallowed fields/content without retaining
raw rejected payloads in logs, traces or failure queues; emit fixed counts only.
Validate stored events again before a private join; they remain untrusted input.
Anonymous aggregate health and relay operational monitoring remain separately
governed by section 5.10, not silently turned into pseudonymous events.

## Storage, quotas, retention and deletion

These are distinct clocks and requirements, not a promise of all-copy erasure:

| Category | Contract |
|---|---|
| Prepared manual report | Client memory only; clear on close/cancel; no saved content/reference archive |
| Upload quota | Existing defaults: 8 MiB padded envelope; 3 ticket requests/minute, 10/day and 40 MiB/day per account; client 2-MiB plaintext bound is separate |
| Quota state | Relay process memory, forgotten on restart; not a durable abuse ceiling or proof of anonymity |
| Encrypted manual upload | Required after verified retention lock: 30-day immutable minimum from upload and lifecycle deletion at day 31; an unlocked policy is removable, not an immutable guarantee or a 30-day maximum |
| Active manual plaintext and joins | Adopted maximum 30 days from trusted original server-recorded upload time, earlier actionable requests; filing, retry, restore and export do not restart it |
| Optional diagnostic events and derived copies | Proposed maximum 30 days from original collection, not send/retry/join time; upload held until actual per-table and total enforcement is proved |
| Receipts, suppression, failures, audits, integrations and provider residuals | Separate finite schedules and deletion/copy inventory required by custody; no indefinite content/identifier archive or implied 30-day guarantee |

The custody document records the unresolved original-upload-time processor and
deletion work. Client timestamps are not trusted upload provenance. Verify
removal of all issue chunks, partial writes and approved derived copies; closing
an issue or destroying a key is not plaintext deletion. Suppression after delete
must prevent retries/restores from recreating a report without retaining content
indefinitely. Access/deletion requests go through the private support route; a
report ID alone is not authority to disclose content or search other reports.

SRE must prove actual lock/lifecycle behavior, access scopes, IP/geolocation
suppression at diagnostics ingestion, per-table retention (including possible
31-day provider behavior), exports/backups and deletion on the real pipeline.
The upload protocol deploys the policy unlocked; the beta notice separately
reports a reviewed locked production setting. Neither description substitutes
for the admission evidence: full lock and lifecycle evidence remains outstanding,
and the configured hold is not proof of erasure from every copy. Compliance must resolve the handling of actionable erasure
requests and unlawful content during an irreversible hold, still open while real reports send;
do not promise that engineering can bypass a storage lock.
Settings alone do not prove erasure. The factual notice must describe immutable
upload limits and provider residuals; unresolved legal duties go to Compliance,
not an engineering assurance or a waived right.

The client runs locally and loses unsent in-memory reports when it exits. The
inbox runs as the isolated approved service, not on a particular fleet machine;
private receipts, original timestamps and suppression live in protected durable
shared state. Replacement workers reconcile pending/uncertain writes with
single-writer fencing and idempotency, never fresh retention clocks. Diagnostics
state belongs to its separately approved pipeline and bounded consented client
queue; a node leaving does not authorize reconstruction from private logs.

## Tester notice and copy

The published notice address is <https://slipgates.com/privacy>. The beta guide
owns current provider/region/contact facts and unknowns; do not publish proposed
controls as deployed promises. Keep the automatic-diagnostics (#741) hold visible until its clearance;
the real-report hold was lifted by the owner's Dec 14 ruling (#7451), and testers may send full
diagnostics with a feedback report (u65). Proposed feature wording, to be
reviewed with Compliance and reconciled with that factual notice before use:

> **Optional diagnostics:** Off unless you choose Allow diagnostics. If enabled,
> Slipgates sends limited failure/performance events and random identifiers to
> its separate diagnostics service. These are pseudonymous, not anonymous, and
> exclude prompts, code, session text, titles, paths and screenshots. You can
> refuse or turn them off in Settings without losing normal functionality.
> Turning them off stops collection/uploads and removes unsent events; it does
> not delete events already received. The intended maximum is 30 days from
> collection, subject to verified retention controls before this feature opens.
>
> **One feedback report:** Nothing is sent until you review it and choose Send.
> Check the note and every selected attachment; redaction can miss sensitive
> information. The report is encrypted on your device for the feedback tool,
> which can decrypt it for authorized private processing. It is not public or
> anonymous. Encrypted uploads cannot be deleted during their 30-day minimum hold
> and are scheduled for deletion at day 31. Active readable copies must be
> removed within 30 days of original upload, earlier for actionable requests;
> processing, deletion and provider-copy controls are not yet independently
> cleared. Upload success does not promise filing or a reply. See the privacy
> notice and its private contact route for questions and requests.

## Review and admission evidence

The issue's independent security review and required technical review remain
separate from author self-review. Review allowlist completeness, consent races,
recipient binding/custodian isolation, forged references, public/private output,
provider copies, immutable-hold notice and replay after deletion. Record actual
findings and dispositions; a merged design is not an implementation receipt.
Outside counsel is not a beta prerequisite under the issue's later owner policy;
that does not waive lawful-basis/notice review or distribution obligations.

Before any optional diagnostic upload, and still owed for the real reports the beta sends, Quality needs synthetic
evidence of exact preview/decrypted-byte equality, closed schemas and bounds,
canary privacy/secret exclusion, unknown-field/scan/key failure refusals,
off/withdrawal/re-consent behavior (including host producers), authenticated
private-only processing, uncertain upload handling, rotation/revocation,
original-time expiry and deletion without replay across worker replacement.
Provider proof and Compliance's notice review are still required. Use fakes for
focused unit tests and approved disposable Azure VMs for integration proof;
never live bridge machines, real tester content or load tests.
