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
  (the socket's authenticated device and the reader's session), never a name a caller supplies. The family is stated by the
  reader's host; S2b-1 does not verify it against the host's launch-status model (a later slice binds it), so a record is not
  yet evidence of a model family. The relay checks that the writing session holds the claim for that family, and one holder
  never holds or writes two families at one head.
- **Verdict**: `CLEAN` or `NOT CLEAN`, exactly as the verdict files carry it, written once by the live claim's holder at that
  exact head, with the reader session, the model id and at most 4 KB of findings summary (no source text, no secrets). The
  record is then final.
- **Storage**: the relay's own table (not the seat table), one partition per account under its own fence row, as the seat
  store's; a record the relay cannot read fails the operation, never reads as absent. A head holds at most 8 families.
- **Fencing**: device revocation and the account kill are both ordered against this table's own fence row `F`. The seat
  fence's kill state and its `authorityVersion` (advanced by every kill, unkill and host revocation; an older mirror never
  overwrites a newer one) are mirrored onto `F` before a kill, unkill or revocation completes. This fence refuses any decision
  that writes rows while its own `F` says killed, and a write that read `F` before a mirror loses its compare-and-swap, re-reads
  and re-runs the admission check (admitted device, published session, not killed) in that attempt, so no record mutation
  commits after a kill or revocation has completed (gpt #7379 and #7288 P1s). A mirror that fails answers `unavailable`; the
  retry is a no-op on the seats and mirrors again; for a revocation the relay retries with its next roster change, and until then
  every new attempt still re-checks admission. Reads, and commits of `F` alone, are not refused.

## Slices

- **S2a** `TableReviewRecordStore`: the store above.
- **S2b-1** (`ReviewRecordIngress`, `Relay:ReviewRecords`, advertised `reviewRecordsV1`): `review-claim {repository, pr,
  head, family, readerSession, model}`, `review-release` and `review-verdict {..., verdict, summary?}`, each answered by a
  `review-result` carrying only the caller's own record (never the holder's device). From an admitted host only, for a reader
  session that host publishes; the holder is `<device>/<readerSession>`; the family is `gpt` or `claude`. One holder never
  holds or writes two families at one head (`conflict`), so the two reads stay independent even if a host misstates a family.
  The account kill (the seat fence; unreadable is killed, so review records need `Relay:RoleSeats`) and the device's admission
  are checked inside every fenced attempt.
- **S2b-2** (`review-read {repository, pr, head, readerSession?}`, answered by a `review-result` with `head`, `at` and
  the records): CI's S1 command is a thin client of it. A person device, or a reader session that is the active holder
  of a seat for a `Relay:ReviewRecords:ReadAllRoles` role (comma-separated; absent is `chief,quality`; seat IDs hashed
  exactly as the host's `RoleSeatId`; an empty or malformed setting grants nobody), claimed from that same host device,
  sees every family in full; the holder is checked before and after the records are read, so one that lapsed meanwhile
  reads own scope. Any other reader session (published by its host) sees its own record in full and other families only
  as `claimed` or `needed` until it has written its own verdict at that head, so the two reads stay independent. No
  holder device, scope key or seat ID is returned.
- **S1b** (CI): the host's local `review.read` op and `agent-bridge-host review read` send `review-read` as the calling
  session (its own credential, never a named one) and pass the answer on; CI's `review-need --source relay|auto` reads it, with
  the verdict folder kept as the fallback until cutover.
- **S2c** (ROSTER): the reader's write path. The host's `review.claim`, `review.release` and `review.verdict` ops and
  `agent-bridge-host review claim|release|verdict` send `review-claim`, `review-release` and `review-verdict` as the calling
  session. The family is the host's, never the reader's: the model it launched that session with (`gpt-*` is gpt,
  `claude-*` is claude, read from the launch kept in its restore record across host restarts); a session it did not launch
  with such a model is refused before the relay. A verdict's summary is at most 4 KB of text, from a file on the command line.
- **S3**: the GitHub App webhook (pull_request opened, synchronize, ready_for_review) to the relay, HMAC-checked, delivery-id
  deduplicated and replay-windowed; the payload is a hint only, confirmed by one GraphQL head read before any claim. No polling.
- Later: retention (pruning old heads).
