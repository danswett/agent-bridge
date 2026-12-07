# Audit rows: a host-derived client field (S4 evidence, rows 4 and 5)

**Design record; this PR changes documentation only.** Part of [#1396](https://github.com/danswett/agent-bridge/issues/1396);
extends [ha-gate-counters.md](ha-gate-counters.md) and the [S4 evidence matrix](ha-s4-evidence-matrix.md). The separate writer and
reader slices are already on main (see below); this note adds no executable changes or live acceptance evidence.

## The original gap

Rows 4 (stop) and 5 (approvals) of the retirement inventory need their evidence split per client: 20 correct-target stops and 30 real
approvals "spread across the shipped clients". Before the client-field writer, the host audit `Row` carried the time, the `Principal` (`person:<deviceId>` for a relay
answer or stop), the action, the outcome and `Gate` metadata (`Path`, `ActorKind`, `Phase`, `Operation`, `Incarnation`, `Question`).
It did not say which client product the device is. `PhoneApprovalEvidence` therefore grouped by device id and needed the caller to say
which id was which client. The host-derived labels below address that attribution gap, not the live parity proof.

## Contract: two optional fields, written by the host

`GateAuditMetadata` carries optional `ClientKind` (`app`, `pwa` or `phone`) and `ClientPlatform` (`windows`, `macos`, `linux`, `ios`, `ipados` or
`android`), the closed sets of [devices.md](../protocol/devices.md). Both or neither; valid only on `person-client` rows of
`session.answer` and `session.stop`, on the `relay` path and outside the `control` phase.

* **Source: the host's own verified roster, never the client.** At write time `PersonDevices.Client` looks up the open secure
  channel's device key and account through `IPersonDeviceRoster.Find`, checks the device id against that key, and requires `StillPinned`.
  The roster must be ready and pin a confirmed person device past probation, with proven presence and a recognized platform.
  The roster entry is the approved, hash-chained pairing record. The fields are not read from the hello, the presence `kind`
  (which the client declares), or any request payload. A test pins it the way the forged-principal test does: a request that carries
  its own `client`, `kind` or `platform` changes nothing.
* **No qualifying roster hit: omit both fields.** Unknown, quarantined, held, revoked, unconfirmed or probationary devices,
  devices without proven presence, and stale, missing or unreadable rosters produce unattributed rows. The host never guesses a client.
* **Signed as a pair.** In [devices.md, Entries](../protocol/devices.md#entries), both `kind` and `platform` belong to the `device`
  in the signed entry body. If either value cannot be verified, omit both fields; never emit a kind-only attribution.

## Caveat: no roster on the host yet

The host does not have a person-device roster today. `Program.cs` wires `NoPersonRoster` ("None until Trust's roster lands"), so `IPersonDeviceRoster.Find` returns nothing and **real rows omit these fields until Trust's #55 roster (slice A, with #972 slice 2) lands** and `personRoster` is replaced. The code ([#4062](https://github.com/danswett/agent-bridge/pull/4062)) is the writer, the validation and the lookup, tested against a fake roster; it changes no row written today. Until then the per-client split cannot be read from real logs, and every row is unattributed.

## Compatibility

Following G6b3 ([#4027](https://github.com/danswett/agent-bridge/pull/4027)): the fields are omitted when absent, so every row written
before is byte-identical and still valid; a previous host reads a new row and ignores the fields; the chain hash covers the raw line;
E4(f) readers (`audit gate`) see no change and need no change. Tests pin all three.

A window that spans old and new rows is read honestly: rows without the fields are *unattributed*, and per-client evidence that needs
them is INCOMPLETE for those rows, never a guess and never a pass. The floors (20 stops, 30 approvals) are still read by `audit gate`.

## Reading it

`PhoneApprovalEvidence` is extended, not duplicated: `ProjectByClient` groups answer operations by the host-derived
`kind/platform` label (for example `pwa/ios`) alongside the existing per-device reader. Operations with missing or inconsistent
labels are unattributed and make per-client evidence incomplete. Push notices remain per-device; a PASS stays advisory.

## Expected target and wrong target (owner decision: allowed, client-reported, never a decision input)

R9 asked whether the host can derive an expected target from the card it issued. It can, but the result proves nothing: the `Question`
on an answer row is a host-derived identity of the issued card, the row `target` is the session the host resolved, and `Incarnation` is
that session's process instance. The host computes the "expected" and the "actual" target from the same lookup, so they agree by
construction. What the host cannot see is which session the person's card *showed* when it was tapped.

**Owner decision (about 08:35 PT, November 23, relayed by R9):** a **client-reported card target** is ALLOWED, labelled client-reported,
and **never used for decisions**. This note records it; the separate card-target code is already on main and changes no client attribution.

* **What:** an optional `cardTarget` on `session.answer` (the session id the card showed, bounded and charset-checked) and an optional
  `ClientReportedCardTarget` on the answer's audit rows, written exactly as received once it passes the shape check, omitted when absent.
  Rows written without it stay byte-identical; a previous host ignores the field (the answer reader already ignores unknown request
  fields, pinned by a test).
* **Evidence only.** Comparing it with the row `target` shows a client that sent an answer for a different session than its card
  displayed. It is a claim by the client: a client that lies can hide a mismatch, so it supports the live run's transcript check and
  never replaces it.
* **Never a decision input.** No gate, grant, policy, routing, staleness or projection (`audit gate`, `PhoneApprovalEvidence`) reads it:
  an answer is routed, checked and counted exactly as without it. The code slice pins this with a source test that fails if any file
  outside the request type, the row type and the one writer names the field, and with tests that an answer with a wrong or hostile
  value is delivered, refused and counted exactly as one without it.
* **Not the client field.** `ClientKind` and `ClientPlatform` stay host-derived from the verified roster and are unchanged.

## Departure check against the audit design

| Audit design rule | This note |
|---|---|
| Extend #1401's existing records; no counter files, no client totals | Extends the record; adds identity labels, not totals; totals are still read from rows by the host |
| Nothing client-supplied; no free-form reasons | The client field comes from the verified roster; closed sets; nothing from the request. The one client-supplied value, the card target, is owner-approved evidence labelled client-reported and never a decision input |
| `ActorKind` is `person-client`, `agent` or `ha-component` | Unchanged; the client label is a separate field |
| Old rows still read | Byte-identical and valid; unattributed in a mixed window |
| Privacy | Adds `kind` and `platform` only; no device name, and no id beyond the principal already there |

No departure, so no owner CHANGE is needed for the client field. The card target is a departure from "nothing client-supplied" that the owner approved (above), on the terms stated there.

## Implementation and remaining evidence (outside this note)

1. The writer, validation and roster lookup landed in [#4062](https://github.com/danswett/agent-bridge/pull/4062), with old-row and
   forged-request tests. This note neither changes that code nor establishes deployment.
2. The per-client `PhoneApprovalEvidence` projection landed in [#4066](https://github.com/danswett/agent-bridge/pull/4066), reusing
   the shared soundness checks; a PASS stays advisory.
3. Real per-client evidence still needs the roster integration above and the live parity proof. Neither merged code nor this note
   supplies that proof or authorizes HA retirement.