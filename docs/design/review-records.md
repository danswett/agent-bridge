# Durable review records (S2)

Status: S2a (the store) built, dark. From the fleet-coordination gap slices ([#7274](https://github.com/danswett/agent-bridge/pull/7274),
"Review per PR head"); Engineering accepted the plan and the defaults below on Dec 14 2026.

A review record is one reader family's read of one pull request at one exact head. It replaces the shared-folder verdict files
as the machine-readable state CI's review-need command (S1) reads: per family, claimed, `CLEAN` or `NOT CLEAN` at that head,
stale (an older head) or still needed. **A record is not a receipt**: Quality's posted receipts stay the merge gate, and only
Quality or the Chief watcher arms or merges.

## The record

- **Key**: repository (`owner/name`), PR number, the full 40-hex head, and the family (for example `claude`, `gpt`). A new head
  is a new record; an old head's records are stale for it by construction.
- **Claim**: compare-and-swap with a 15-minute lease on the relay's store time. Another reader's live claim is `held`; the
  holder renews or releases; a lapsed lease may be claimed by another reader. The holder is the relay-derived reader principal
  (the socket's authenticated device and the reader's session), never a name a caller supplies. The family comes from the
  reader host's own launch-status row for that session (model to family: `gpt` or `claude`; the sonnet read is `claude`), not
  from the reader, and the relay checks that the writing session holds the claim for that family.
- **Verdict**: `CLEAN` or `NOT CLEAN`, exactly as the verdict files carry it, written once by the live claim's holder at that
  exact head, with the reader session, the model id and at most 4 KB of findings summary (no source text, no secrets). The
  record is then final.
- **Storage**: the relay's own table (not the seat table), one partition per account under its own fence row, as the seat
  store's; a record the relay cannot read fails the operation, never reads as absent. A head holds at most 8 families.
- **Fencing**: the account kill and device revocation reach the store as the admission check made inside every fenced
  attempt, so a killed account or a removed device writes nothing.

## Slices

- **S2a** `TableReviewRecordStore`: the store above.
- **S2b-1** (`ReviewRecordIngress`, `Relay:ReviewRecords`, advertised `reviewRecordsV1`): `review-claim {repository, pr,
  head, family, readerSession, model}`, `review-release` and `review-verdict {..., verdict, summary?}`, each answered by a
  `review-result` carrying only the caller's own record (never the holder's device). From an admitted host only, for a reader
  session that host publishes; the holder is `<device>/<readerSession>`; the family is `gpt` or `claude`. One holder never
  holds or writes two families at one head (`conflict`), so the two reads stay independent even if a host misstates a family.
  The account kill (the seat fence; unreadable is killed, so review records need `Relay:RoleSeats`) and the device's admission
  are checked inside every fenced attempt.
- **S2b-2**: the read op CI's S1 command is a thin client of. Read access: the Quality and Chief principals read
  every family at a head; a reader reads only its own claim and never another family's verdict before writing its own, so
  the two reads stay independent.
- **S3**: the GitHub App webhook (pull_request opened, synchronize, ready_for_review) to the relay, HMAC-checked, delivery-id
  deduplicated and replay-windowed; the payload is a hint only, confirmed by one GraphQL head read before any claim. No polling.
- Later: retention (pruning old heads).
