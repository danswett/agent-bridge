# Crash reports on the next launch

**Proposed design, except the shipped #6741 exception in
[Opt-in and automatic send](#opt-in-and-automatic-send).** Part of
[crash reports](https://github.com/danswett/agent-bridge/issues/742) in
[Dogfood readiness](https://github.com/danswett/agent-bridge/issues/747).
This document owns crash capture, next-launch offers and automatic crash-report
consent. It does not replace the diagnostics journal or ordinary Send feedback.
The limits and slice boundaries below are proposed engineering defaults, not
proof of privacy clearance, operational custody or a working upload service.

## Existing pieces and boundaries

[Local crash evidence](../app-windows.md#local-crash-evidence) already includes
app crash logging and profile-owned run markers. A marker has a lifetime lease;
startup selects an abandoned run, not another running app. Startup now retains
its strict recovery projection in bounded custody before removing abandoned
records, and keeps the selected previous run in memory. Failed custody preserves
those records while allowing the new run's marker and layout recovery to work.

[RecoveryFeedback](../../src/AgentBridge.App.Core/Feedback/RecoveryFeedback.cs)
already builds a strict structured-only bundle from a previous app run.
The #6741 exception supplies the foreground recovery offer and send caller. It excludes
legacy diagnostic strings, names, machine/session identifiers, notes, images
and turns. Keep this boundary; do not fall back to the free-text collector.

The [diagnostics journal](../protocol/v1-diagnostics.md) owns closed exception
types and trusted frames. The [Windows feedback bundle](../feedback-bundle.md)
owns ordinary collection and exact-byte preview; the
[encrypted upload](../protocol/feedback.md) owns transport.
[Feedback custody](../feedback-custody.md) owns recipients, access, retention and
real-report processing gates. These documents remain canonical for those areas.

The journal and feedback assignments,
[journal](https://github.com/danswett/agent-bridge/issues/737) and
[Send feedback](https://github.com/danswett/agent-bridge/issues/738), must not be
duplicated here. The
[hang snapshot recut](https://github.com/danswett/agent-bridge/pull/5494) owns
watchdog/UI observation changes. A local hang dump is not a content-free crash
attachment and must never be uploaded by this feature.

## What is captured

Capture a small, typed incident, not a dump or a tail of arbitrary log text.
Sources are the Windows app, its local host and hook intake. The record contains
a schema version, a locally generated random incident key, source kind,
validated product version, crash time when known, a closed outcome code, numeric
HResult when available, and an exception shape validated by the journal's closed
type/frame sets. Unknown names become the journal's fixed placeholders.
Bound each shape to the existing journal limits; count omitted fields.

Do not read exception messages, Data, ToString, raw stack text, command lines,
source filenames, environment, account names, machine names, session IDs,
prompts, code, titles, paths, screenshots, transcript turns or memory dumps.
An exception's runtime type or method name is not safe merely because it came
from metadata: third-party names must not escape the closed trusted sets.
Nested failures are included only if the shared typed contract permits them.
Do not parse legacy crash strings to recover frames or an HResult.
The source creates and persists its incident key once; recovery reuses it.
Existing markers without typed evidence yield only an unclean-exit offer.

An abandoned app marker without a validated crash means **unclean exit**, not
proof of a crash. A survived, handled UI exception is not proof that the app
closed. Add typed termination evidence without changing the marker's existing
recovery behavior. An unavailable or malformed record says evidence is
unavailable; it must not manufacture a crash time or a successful capture.
Unclean exits and unknown capture times are manual-only, never auto-sendable.
Native fail-fast, stack exhaustion, power loss or a full disk may prevent any
capture. The UI must describe this limitation rather than promise every crash.

Fatal handlers do bounded local work only: no network, UI, journal-tail gathering
or waiting for the app dispatcher. Hooks remain short-lived and never upload.
A hook incident enters the existing local spool/intake boundary; the host
validates its shape and persists the pending incident. A failed hook delivery
stays local under the spool's existing bounds, never an alternate upload path.

## Storage, ownership and retention

The app keeps pending incidents beside its profile's existing run records;
the host keeps host/hook incidents in its own profile-owned data folder.
There is no fixed fleet machine, shared OneDrive directory or repository file.
Each source keeps at most three incidents, each at most 16 KiB, expiring within
seven days of its retention anchor. Use known capture time, or an earlier valid
run-start time; otherwise use the first durable recovery/persist time. Persist
that anchor once with the stable identity, never accepting a future timestamp
or refreshing it on handoff/retry. A fallback anchor is not a crash time and
never makes a manual-only incident automatic-eligible. Apply count/age limits to pending,
failed and uncertain reports; retries never refresh the age.
The source journal's separate retention is unchanged.
The owning source checks expiry at startup and before every read, offer, claim
and send. A stopped device cannot run deletion: overdue files may remain until
that source next runs, but are removed before being offered or sent. Missing,
invalid or future capture times are automatic-ineligible; corrupt records are
removed with a fixed failure code. Clock rollback suspends automatic sending
until the persisted clock watermark is reached, never resetting quota or age.

Persist validated metadata and local disposition, not a plaintext general
feedback bundle. A same-directory flushed temporary file and atomic replacement
preserve the prior record on failure. Reject reparse-point escapes and oversized,
unknown-schema or malformed input without reading an unbounded file.
Serialize capture, selection, send-claim and deletion for a profile. Concurrent
app copies must not offer or send the same incident. A hook and host observation
of the same intake failure share one incident identity, not two uploads.
The three-record/48-KiB bound per source includes dispositions and in-flight
records. In-flight claims cannot be evicted for a new record; refuse the new
capture if no other slot can be reclaimed, and count the omission.

Before reclaiming an abandoned run marker, durably transfer its selected typed
evidence to the pending store under the existing recovery lease. A failed
transfer preserves the original evidence and reports storage unavailable.
Do not weaken live-run ownership or discard older originals during a failed
handoff. Pending-report eviction must not delete active run markers.
The marker schema extension and handoff are one explicit slice. Transfer is
idempotent by its persisted run/incident key, including a crash after transfer
but before cleanup. Only the selected latest abandoned run is transferred;
older abandoned runs are intentionally omitted and counted before cleanup.
Do not imply that those discarded runs are retained pending reports.

Not now preserves a pending incident within the bounds. Delete report removes
that pending incident; ordinary logs and dumps have their own retention and are
not silently erased. Uploaded or dismissed incidents keep only a bounded local
disposition until the same seven-day expiry to avoid repeating the offer.
Turning automatic sending off deletes its unsent automatic-send work, not local
crash evidence that may still be offered manually.
Not now suppresses startup offers for that incident, retaining its report for
manual review until expiry. Delete before request-started cancels any preparatory
claim and wins over sending. After request-started, Delete warns that an upload
may already have happened, cancels further work and removes local evidence;
only its minimal suppression disposition remains until expiry. It is not a
server deletion request. An in-flight callback must not recreate deleted data.

**Where it runs:** capture runs in the failing local component; the person's
Windows app presents offers and owns sending when available. **When that node
leaves:** nothing uploads and the bounded local evidence waits for that device's
next usable launch or expires. Other fleet nodes do not take over its reports.
**Where state lives:** pending evidence and consent stay on that device/profile;
an accepted encrypted upload follows the existing feedback service's custody.

## Offer on the next usable launch

After startup and the main window are usable, show one quiet, dismissible offer.
An app crash says **Slipgates closed unexpectedly. Send a report?** An unclean
exit says **Slipgates did not close normally. Review the available report?**
Host and hook incidents name the component, not an app crash. A background,
toast-activated, demo or self-test start must not open a modal dialog.
Pending evidence remains available when the person next opens the app.

Offer the newest pending incident per source, with older incidents counted;
do not open a dialog per exception. Review report opens the shared feedback
review surface with the immutable typed crash attachment. Not now is the default;
it sends nothing. Delete report is separate from closing the preview.
The offer never steals focus, creates an approval card, restarts a component,
launches a session or turns a reporting choice into host-management permission.
A qualifying automatic report takes the single send claim instead of showing
a competing Send offer; show its queued, uploaded, failed or unconfirmed state
with Review and the state-appropriate Delete action. Review pauses unstarted
automatic work and takes the same claim for manual sending. Not now is not
shown for an already-started upload; it cannot recall that upload.

Show source, available time, versions, every included field and any omissions.
The exact UTF-8 payload previewed is the payload sealed and sent; it is not
regathered behind the person's back. Cancel sends nothing. A manually selected
ordinary feedback report may add the options allowed by Send feedback, with a
fresh exact-byte preview and explicit send; that is not automatic crash consent.

Host/hook evidence is read through a new, bounded, local person-app seam, not by
reusing remote diagnostics on the local pipe: that contract excludes the pipe.
The seam must verify the actual local person-app caller, current profile and
incident identity, expose no arbitrary file reader and grant no agent access.
**Shipped for the host (#742):** that seam is `host.crashes` ([local-pipe.md](../protocol/local-pipe.md)),
refused to anything but the app beside the host by the local pipe's existing `host.*` caller check, and it reads
only the host's own journal: no file path, no other profile. The host's journal keeps an `UnhandledException` its
handler saw, as type and frames only (written on the thread pool and waited for at most 2 s, so a stuck journal never
holds the dying host), beside a failed `HostStopped`. On its next launch the app reads the newest crash it has not
offered before (remembered by its record id, the journal seq and time, with any record within 10 s of it as the same failure, in the profile's `runs\<profile>\host-crash-offered.txt`, written only once
its dialog has opened, sending or not, so an offer that waited and was never seen comes again) and offers it through the
same recovery dialog and send path as its own run: "The Slipgates host stopped unexpectedly", a report with the
host's release, the allowlisted exception type and `Component: "host"`, nothing else. The app's own unclean run is
offered first; the host's waits for a later start.

**Shipped for the hook (#742):** a hook run that fails unexpectedly still gives the agent its fixed reply and exits 0,
and leaves the host a note in the runtime's `agent-bridge-hook-failures` folder ([host-hooks.md](../host-hooks.md)):
the hook's release and the exception's type name, nothing else, in one of three fixed slots. A note older than seven days
frees its slot for a new one and is never journaled (the hook run that removes it counts it in the hook log as
`expired failure note dropped`); a failure that finds every slot waiting, or cannot write its note
twice, is counted in the hook log as `failure note dropped`. The host's hook intake renames a note to its `.claimed`
name and removes it before journaling it, so a pass stopped midway never journals a note twice. The host's hook intake reads
each note (strictly, at most 1 KiB, never through a link or a linked folder), removes it, fit or not, and journals it as `HookFailed`,
whose release and type the journal keeps only from its closed sets. The same release and type is journaled once in ten minutes;
repeats inside that window are removed unjournaled, so a hook failing on every event cannot fill the journal (#7449). `host.crashes` carries it like a host crash, and
the app offers it the same way, as "The Slipgates agent hook failed" with `Component: "hook"`. No hook uploads.

## Opt-in and automatic send

**Shipped exception ([#6741](https://github.com/danswett/agent-bridge/issues/6741),
owner P0, December 10).** When the start-up recovery dialog opens, the unchanged
structured recovery projection (version, stage, times, allowlisted exception type,
HResult; no log text; from December 16 the closed frames below) is sent once with no click, and closing the dialog
does not cancel it. The dialog says it is being sent, or why it was not.
Durable custody now stores that exact projection before marker cleanup, under the
profile's run directory: three reports, at most 16 KiB each / 48 KiB total, oldest
dropped first with typed outcomes. Malformed entries are discarded when possible;
unreadable entries stay; failed reads or cleanup block new custody, not later valid reads. A failed transfer preserves
the original marker without disabling current-run recording or layout-reset evidence.
A report cannot send while its marker remains.
The existing random `bundleId` is generated once at transfer and reused in the payload
and encrypted envelope on retries. Only proven acceptance deletes a sent report;
the bounded eviction and invalid-entry discard rules still apply.
Proven-unsent failures retry on a later launch's foreground recovery dialog, at most
once per run. A durable request-started disposition survives process death; uncertain
uploads remain local and are never automatically replayed, including after relaunch.
Receiver-side idempotency is deferred to the inbox follow-up (#6309); no exactly-once
receiver guarantee is claimed.
Each report also carries `UncleanExits`: how many runs of that version (1 to 9999) ended
uncleanly on this profile, so the team can track crash frequency per version even when an
earlier report was dropped or never sent. The app keeps a local count (`unclean-exits.state`,
the eight newest versions) and adds every recovered abandoned run once, not only the one
reported: the last 64 counted markers are remembered, so one read again after a failed cleanup
is not counted again. A run an update ended is never counted, and a count that cannot be kept is
sent as null, never guessed. The field is optional when read, so reports stored before it
existed stay valid. Consent, quotas and other proposed behavior remain unshipped.
**Setting ([#742](https://github.com/danswett/agent-bridge/issues/742)).** Settings > This app >
"Send crash reports automatically" (`autoSendCrashReports`, default on per #6741) gates the
no-click send for app, host and hook reports alike. Off, the dialog shows the same projection
with a Send button and sends only when pressed; closing it unsent deletes that pending custody
entry (matched by `bundleId`), so it is never offered again. A failed or uncertain send keeps
the rules above.

Automatic crash reports are **off by default, worldwide**. A person's local
Settings choice explains exactly which closed metadata is sent, its destination,
limits, retention and withdrawal. No existing telemetry toggle, workspace trust,
Allow all permission, fleet grant or manual report implies this consent.
Consent is device/profile-local, schema/notice-versioned and person-owned;
agents, hooks and remote devices cannot enable it or broaden it.

Automatic reports use a strict versioned crash-only projection through the same
encrypted sender. No raw log tail, note, image, session turn or identifier from
the general collector is attached.

**Frames in the automatic payload (owner ruling, December 16,
[#7765](https://github.com/danswett/agent-bridge/issues/7765)).** Until then the automatic
projection excluded all stack frames, trusted ones included, and every crash group reached
triage as a type and a code with nothing to tell two apart. The projection now carries
`Frames`: at most 20 entries, each either the name of one of the product's own methods
(`AgentBridge.<Type>.<Method>`) or `[external]` for a run of anything else. `CrashFrames`
names a frame by identity only: its method is declared in an assembly the process handed
over as its own (the journal's `JournalIdentifiers.Trust`), and the name is that
type's and method's metadata name. The exception's message, data, `ToString` and stack
text are never read and no file or line is looked up, so no path, argument, prompt or
title can be in one. Inner exceptions' frames follow the outer one's within the same 20.
Nothing is parsed out of the legacy crash string. Read back from the run marker on the next
start, which may be another version whose own names differ, each entry is checked again by
grammar and anything else becomes `[external]`; a stored or outgoing bundle whose `Frames`
is not exactly that is refused. One more marker, `[app]`, stands for a method of the
product's own whose name is withheld: the sender refuses a whole report, for good, when any
string in it reads like the name of a secret, and a method may honestly be named so
(`RefreshToken`). `CrashFrames` asks the sender's own question of each name first, at the
crash and again when the marker is read, so a frame is never why a report is not sent, and
the entry still says the code was ours. `Frames` is optional when read, so reports stored before it
stay valid, and it is written only for a crash, never a hang or an unclean exit. The row a
person reads under "What's included", and the Settings line, say that method names are sent.
The [Observability](../design.md#510-observability-required-decided-2026-10-27) diagnostics
tier is unchanged: its events still carry no exception text and no frames.
The local incident key stays local; only the feedback bundle's random transport
identity leaves the device. Keep the existing structured recovery projection
unchanged until an explicit, reviewed schema extension adds other sources.
Every new projection needs its own strict sender allowlist and reviewed inbox
schema acceptance, not the generic free-text scanner. Ordinary manual feedback
still has no disk queue; this feature persists only typed local incident custody.

Check valid consent, its generation, capture time and every availability/privacy
gate immediately before sealing and again before network work. Only incidents
captured while the matching consent generation was active qualify. Enabling it
must not upload old incidents from the off period. Disabling it stops new work,
cancels pending sends and invalidates stale callbacks; an upload already accepted
cannot be retracted locally. A notice/schema change requires renewed consent.
Do not describe transmitted metadata as anonymous: the service still processes
transport metadata under its documented privacy notice.
Stamp the active consent generation into typed app evidence at capture, together
with known capture time; preserve both through handoff. For host/hook automatic
reports, first build a separately reviewed local person-app consent admission:
the app supplies a read-only, versioned generation snapshot to the host, and
hook capture carries that generation only when available at capture. The host
must validate current generation and provenance; receipt time alone is not
capture time or proof of consent. Without that trusted capture binding, host/hook
reports remain manual-only. No component may invent an interval from wall-clock
timestamps or treat consent received after a crash as consent at capture.

At most one automatic send per source per 24 hours, at most three per device
per day, within the existing feedback byte, account and transport quotas.
Use a rolling 24-hour window, persisted beside the local person's app data and
shared across that person's profiles on this device, with a single quota lock.
Charge every request-started attempt, including uncertain and failed ones;
deleting an incident or changing consent must not reset those bounded counters.
No uploader runs in a fatal handler. Use one bounded attempt when the app is
usable; no tight retry loop or new always-on service. Offline or rate-limited
work remains within the pending store's limits and can wait for a later usable
launch after its retry time. A person may instead review it manually.
Definitive Offline/WhenOnline retries wait for connectivity and at least one
minute; definitive Retry.Now retries wait at least one minute and a later usable
launch. Rate/quota delays use the sender's longer documented delay when present.

Use a preparatory claim, then a durable request-started claim immediately before
network work. Cancellation, Delete, withdrawal or expiry before that boundary
releases the preparatory claim without charging quota or claiming an upload.
A crash after the durable boundary but before network entry is conservatively
uncertain. A lost response, process death after request-started or unknown outcome
becomes **send unconfirmed**, not unsent: never automatically replay it.
Explain the possible duplicate before
a person deliberately retries. A definitive failed attempt may retry only after
its documented delay and a fresh consent/gate check. Upload acceptance means
**report uploaded**, not filed, read or acknowledged; there is no receiver-side
exactly-once promise. Persist the result without logging the payload.
The existing sender does not distinguish all upload-phase failures from
definitive refusals. Add phase-aware outcomes before enabling this coordinator:
request-not-started/proven-refused, uploaded, and upload-may-have-happened.
Cancellation/timeouts or transport/server errors after upload may have started
are uncertain even when the old sender maps them to retryable Failed.

## Privacy and failure gates

Manual and automatic sending stay disabled when upload is off, no reviewed
recipient key exists, the relay does not accept feedback, or the required notice,
technical review and feedback-custody clearance are incomplete. Show the actual
unavailability without plaintext, email, public issue or telemetry fallback.
This design does not enable real-report collection or processing.

Automatic-send clearance must explicitly cover this schema and consent, not
inherit ordinary manual-feedback clearance. Use the existing custody document
for encrypted-upload retention, private plaintext deletion, provider residuals
and access; seven-day local retention is not a promise of server-side erasure.
Compliance's lawful-basis and notice review under
[the tester guide](https://github.com/danswett/agent-bridge/issues/744) must cover
automatic crash reporting before enablement. The notice must say that the automatic
payload names the product's own methods the error passed through (#7765), and nothing
else of the error, and the page the app was showing as a fixed navigation tag (#5847).
Only fixed outcome codes, counts and durations enter logs or alerts. No report
content enters agent context, shell output, CI artifacts or public issues.

Locked/full storage, malformed evidence, failed validation, unavailable consent
or a failed send remain distinct failures. Preserve pending evidence when safe,
display missing/omitted information, and never call a refused report sent.

## Small buildable slices and tests

Each slice targets fewer than 400 WHOLE changed lines, including tests and docs.
Split a slice before implementation if its actual diff cannot fit; do not trim
privacy gates or count only production code. These are proposed file boundaries,
not parallel writer grants. Later slices depend on the stated prerequisites.
Numbering groups scope, not execution order; follow the explicit dependencies.
Every behavior slice updates this design and any affected canonical statement
in the same PR, including app-windows and feedback-bundle when their described
callers change. The final acceptance slice does not defer those corrections.
Use focused test files in the existing test project corresponding to each owner.

1. **Typed incident custody.** New Host.Core Diagnostics crash-incident contract
   and pending-store files, plus Host.Core fake tests. Prove byte/count/age bounds,
   corrupt reads, atomic-write failure, profile serialization, claim protection
   and expiry-on-read. Share the pure storage contract with App.Core; no upload
   or new project. Coordinate shared contracts with the journal owner.
2. **App capture, marker schema and handoff.** RunMarker, AppOptions' CrashLog,
   Program/App.xaml fatal versus handled callbacks and focused marker/capture
   tests, depending on slice 1. Write typed evidence at the app crash boundary,
   with stable incident identity; transfer under the recovery lease before
   cleanup and keep legacy fields local. Consent stamping is added by slice 8;
   before then the cached generation is unavailable and evidence is manual-only.
   Prove transfer/write failure preservation, replay after transfer-before-delete,
   active-copy exclusion and counted omission of older abandoned markers.
3. **Host capture.** New host crash adapter, host startup/fatal wiring and Host
   fake tests, depending on slice 1. Prove bounded capture, early failure, typed
   provenance and missing crash evidence. Reuse journal shaping without changing
   its contract; journal and host lifecycle owners share these wiring files.
4. **Hook intake capture.** HookRunner/intake adapter and Hooks/Host fake tests,
   depending on slice 3. Prove short-lived hook behavior, spool failure, stable
   hook/host deduplication and hostile field rejection. No hook uploader.
   Coordinate with hook and journal owners; no watchdog/UI snapshot changes.
5. **Host person-app seam.** New bounded local crash read/claim handler, its
   LocalApi registration and Host caller/refusal tests, depending on slice 3.
   Prove agent/remote denial, wrong profile, expired/unknown incident, concurrent
   claims and no path input. Add any required contract documentation here;
   normal authorization and protocol review gates remain.
6. **App host adapter.** New App.Core crash-source adapter and fake connection
   tests, depending on slice 5. Prove capability absence, disconnect, invalid
   response, claim loss and component-source labels. No scraping or fallback.
7. **Offer and manual review state.** New App.Core crash-offer view model,
   shared feedback review integration and App.Core tests, depending on slice 2
   and slice 11's manual projection plus Send feedback's reviewed UI seam;
   host/hook support also requires slice 6.
   Prove one owner/offer, Not now, Delete, cancellation, exact preview bytes,
   background-start suppression and survived-exception versus fatal wording.
   App startup wiring remains slice 13, not an implicit production caller.
8. **Person consent.** New App.Core consent store/controller, Settings integration
   and app crash-boundary cached-generation stamping, with fake tests, depending
   on the reviewed notice and slice 2's typed capture. Fatal capture reads only
   the bounded in-memory snapshot, never waiting for Settings or disk consent.
   Prove default off, capture-generation binding, unknown-time/unclean manual-only,
   off-period exclusion, withdrawal and stale callback fencing. No upload.
9. **Host/hook consent provenance.** Local person-app consent admission,
   Host/Hooks capture adapters and fake tests, depending on slices 4-6 and 8.
   Prove no agent enablement, generation-at-capture, stale snapshot rejection,
   withdrawal and unavailable binding remaining manual-only. This does not
   silently broaden remote diagnostics or grant a host its own consent authority.
10. **Phase-aware sender outcomes.** Feedback sender/contracts and fake transport
    tests, preserving ordinary manual feedback behavior. Distinguish proven
    no-upload from upload-may-have-happened, including cancellation, timeout,
    lost response and process-boundary reconciliation. No auto coordinator yet.
11. **Strict crash projections.** New feedback crash projection/validator,
    sender allowlist, inbox schema acceptance and focused schema tests,
    depending on slices 1 and 10. Prove the automatic payload's frames are closed names only (#7765), manually
    reviewed closed shapes, unknown-schema refusal and no generic-collector
    fallback. Coordinate with the feedback owner; no recipient/key provisioning.
12. **Bounded send coordinator.** New App.Core coordinator/quota store and fake
    clock/storage/sender tests, depending on slices 7-8 and 10-11; host/hook
    sends additionally require slices 6 and 9. Prove preparatory/request-started
    races, durable rolling quota, withdrawal/Delete/expiry, backoff, no automatic
    uncertain replay and uploaded-versus-filed outcomes. Keep production off.
13. **App wiring and focused acceptance.** App startup/recovery view wiring and
    focused cross-component tests, depending on the preceding components and
    actual availability/custody/Compliance clearance before enablement.
    Prove hostile text/type/frame/path canaries never reach automatic payloads
    or logs, concurrent offers/sends, local deletion and notice changes without
    replay. Report any remaining activation gates rather than claiming readiness.

Any real capture, induced crash or end-to-end upload proof runs only on disposable
Azure VMs with synthetic data and explicit clearance; never on live bridge
machines. Fakes do not prove deployment, real-report privacy clearance or
completion of Dogfood readiness.
