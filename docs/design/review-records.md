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
- **Fencing**: device revocation and the account kill are ordered on this table's own fence row `F`: the seat fence's kill
  state and `authorityVersion` (advanced by every kill, unkill and host revocation; never moves back) are mirrored onto `F`
  before a kill, unkill or revocation completes. Row writes are refused while `F` says killed, and a write that read `F` before
  a mirror loses its compare-and-swap and re-checks admission, so nothing commits after a kill or revocation completed (gpt
  #7379 and #7288 P1s). A failed mirror answers `unavailable` and its retry mirrors again; a roster append or enforce is not
  acknowledged until every removed host's revocation and mirror is confirmed. Reads and `F`-only commits are not refused.

## Slices

- **S2a** `TableReviewRecordStore`: the store above.
- **S2b-1** (`ReviewRecordIngress`, `Relay:ReviewRecords`, `reviewRecordsV1`): `review-claim {repository, pr, head, family,
  readerSession, model}`, `review-release`, `review-verdict {..., verdict, summary?}`, each answered by a `review-result` with
  only the caller's own record. From an admitted host for a session it publishes; holder `<device>/<readerSession>`; family
  `gpt` or `claude`; one holder never takes two families at a head (`conflict`). Needs `Relay:RoleSeats` (the kill's fence).
- **S2b-2** (`review-read {repository, pr, head, readerSession?}`, answered by a `review-result` with `head`, `at` and
  the records): CI's S1 command is a thin client of it. A person device, or a reader session that is the active holder
  of a seat for a `Relay:ReviewRecords:ReadAllRoles` role (comma-separated; absent is `chief,quality`; seat IDs hashed
  exactly as the host's `RoleSeatId`; an empty or malformed setting grants nobody), claimed from that same host device,
  sees every family in full; the holder is checked before and after the records are read, so one that lapsed meanwhile
  reads own scope. Any other reader session (published by its host) sees its own record in full and other families only
  as `claimed` or `needed` until it has written its own verdict at that head, so the two reads stay independent. No
  holder device, scope key or seat ID is returned.
- **S3** (Eng ruling Dec 14): a GitHub App webhook to the relay. **S3a** (`GitHubWebhook`,
  `TableReviewRecordStore.SeenDeliveryAsync`): a delivery counts only with a valid `X-Hub-Signature-256` over the exact
  body (constant-time), only for `pull_request` opened, synchronize or ready_for_review with a full lowercase head, and
  once per `X-GitHub-Delivery` for 24 hours, durably (GitHub signs no time, so that is the replay window; the host's own
  re-read makes later replays harmless). **S3b**: the endpoint; `Relay:GitHubWebhook:Installations` (SRE) maps
  installation and repository to an account, and anything unmapped is acknowledged and dropped with no detail; an
  expiring review-needed marker for repo#pr@head (never a claim, never satisfying S1 or the merge rule) and a
  `review-head` hint frame (repository, pr, head only) to that account's hosts advertising it; rate caps per repository
  and per source. The consuming host does one GraphQL read (current head, not draft) before any claim and drops a stale
  hint. The relay holds no GitHub token and calls nothing.
- **S4a** (Eng ruling Dec 14, option A): the consuming host. **S4a-1** (relay handover): `review-claim` takes an optional
  `handover: true`, a coordinator claim marked `pendingHandover` that can never write the verdict (`handover-pending`);
  the holder's renewal keeps the mark and a release clears it. `review-handover {..., readerSession (the coordinator),
  toSession}` moves a live pending claim, once and without extending its lease, to a reader session the same host
  device publishes (the family comes from that host's launch record); a lapsed, released, handed or plain claim is
  `stale`, and the S2b-1 `conflict` rule applies to the new holder. A pending claim is not a read: it neither counts toward
  nor is refused by that rule, so one coordinator claims every family at a head. **S4a-2**: the host consumer (`review.consumer`, docs/host-config.md): for a current head, as this host's
  `chief` seat holder, one `review-read` and a coordinator claim for each family with no verdict and no live claim.
- **S4b** (gap 1, reader launch; dark behind `review.consumer`). **S4b-1** (`ReviewReaders`): for each family the coordinator
  claimed, the host starts one reader with that family's model and a fixed brief built only from the validated owner/name,
  number and head. Once the reader registers, the host sends `review-handover` from the coordinator to it. Until the host's
  next registry publication the target is unpublished and the relay answers `not-allowed`, so the host retries every 15
  seconds for up to 10 minutes; it retries `unavailable`, `busy` and `unknown` the same way. A claim never handed over (no
  reader started, any other refusal, the window passed, or the host stopping first) is released as the coordinator. A
  handover keeps the lease, so the host renews the claim as the reader (`review-claim` with the reader's session and model)
  at once, retrying a passing refusal (`unavailable`, `busy`, `unknown`, `not-allowed`) every 15 seconds within that
  15-minute lease, and then every 5 minutes, for at most 3 hours from the reader's start, while the reader runs here and its record is not final;
  later renewals ride out the same passing refusals and stop on any other, `final` included. A handover is taken once, so
  after an unanswered (`unavailable` or `unknown`) attempt, `stale` is settled by that first renewal, retried within the
  window, and a `not-allowed` retry is checked by a renewal as the reader: either succeeds only if the reader holds the claim.
  If the window closes with that still unsettled, a renewal as the reader decides it before any release, retried while it
  is itself unanswered within the coordinator's lease.
  Once the reader is gone, its lease lapses within 15 minutes; the relay takes
  no release from a session the host no longer publishes.
  At most 8 readers run per host, each counted until it stops, handed over or not; past that, a claim is released and
  nothing is launched. The host keeps which head and family each handed-over reader holds, for S4b-2. **S4b-2**: `agent-bridge-host
  review verdict`, the reader's own verdict, written as its host-verified session. The CLI carries only the session's own agent
  credential; the host's `review.verdict` takes the session from that credential and the family from the reading it handed that
  session, and sends `review-verdict` only when the repository, number and head the reader names are that reading's. A session
  holding no reading, or naming another head, is refused `not-reading` and nothing is sent. A summary is at most 4 KB of UTF-8 with no
  control characters but line breaks and tabs, as the record stores it. A refusal is one of a closed set of codes; a write the host or
  relay cannot confirm (no answer, the relay's `unknown` or `unavailable`, which it also answers for a submit that may have landed, or
  any code outside that set) is reported unconfirmed, exit 7, never refused. Running it again answers `final` if it was written, or
  `not-reading` once the host's renewal has seen the record final and let the reading go. **S4b-3** (Eng ruling Dec 14, option A):
  the host starts each reader itself through the same ungranted fleet launch an agent's takes, with no credential: the same
  admission (kill switch, `agents.launch.enabled`, `agents.restrictions` off, the signed-in account), approved workspace, dispatch
  recheck, audit and request store. Its principal is `agent:<machine>/host:review-reader`, an agent-form principal no session can
  hold (no session id has a `:`), so the reader carries `LaunchedBy` and the host's idle-reviewer end covers it. Only the review
  consumer reaches it, for a family its coordinator has just claimed and only while that coordinator still holds this host's
  `chief` seat, checked before the launch and again at dispatch. It starts only a `reviewer` (`copilot`, ending when idle, with
  `ask` permissions), only with that family's `review.models` model, only in `review.workspace`, and at most 16 times in any rolling
  hour on top of the 8 running at once. A start still unconfirmed is awaited on its own request record for the 10-minute handover
  window. Without `review.workspace` no reader starts and every coordinator claim is released as in S4a-2.
- Later: retention (pruning old heads).
