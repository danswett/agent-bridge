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
  retry is a no-op on the seats and mirrors again. For a revocation the roster change itself (an append, or the switch to
  enforce) is not acknowledged until every removed host's revocation and mirror is confirmed: it answers `unavailable`, and its
  retry (a duplicate append, or enforce again) revokes and mirrors again; until then every new attempt still re-checks
  admission. Reads, and commits of `F` alone, are not refused.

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
- Later: retention (pruning old heads).

## S5 (Engineering ruled A, Dec 14; dark, sensitive): a NOT CLEAN record reaches the PR owner's session

The gap row (#7274) says a `NOT CLEAN` record must reach the PR owner's session. Today nothing knows which session owns
a pull request: every PR is authored by the one stored login, and branch names are convention, not proof.

**A (ruled): the owner binds, the relay delivers.**
- *Binding.* `review-owner {repository, pr, readerSession}` from an admitted host, for a session it publishes, binds the
  pull request (every head) to `<device>/<session>` with a generation number. Admission, publication and the kill are
  checked inside the fenced attempt, as for a claim. **Who may bind:** the first bind wins and only a session binds itself;
  releasing it is the holder's `review-owner-release`; a read-all seat holder (S2b-2: the Chief or Quality seat) may release it only while the holder is gone (its device no longer publishes the holder's session), checked in each attempt, and is otherwise `held`. **Independence:** a session that
  holds or wrote any claim on that PR cannot bind it, and a session that is or ever was bound to it (the PR's owner history
  is kept with the binding row, and outlives release and expiry) is `conflict` for any claim or handover on it, so an owner
  is never one of its own readers and owner notices never open another family's findings to a reader. The binding expires
  14 days after its last bind, which is the guarantee; clearing it on a `pull_request` closed or merged delivery is best effort, once the webhook (S3) handles those actions. The host verb is
  `agent-bridge-host review own --repo <owner/name> --pr <n>`, run as the owning session's own credential session; nothing infers an owner.
- *Notices.* A notice is outstanding for each final `NOT CLEAN` record of a bound PR not yet acknowledged under the
  current generation: when the verdict is written, when a binding is made or replaced (every such record of the PR is
  re-queued for the new generation, including ones that were `none` or `ended`), and while it is pending. Each carries an
  opaque `notice` id (record key, record revision and binding generation).
- *Delivery.* The relay pushes `review-notice {notice, repository, pr, head, family, verdict, session}` (identity only, no summary or model; `session` routes it) to the
  bound device when it is connected and advertises `reviewNotice`: at the write, at the bind, and on that host's hello
  while outstanding. **Every push, first or replay, re-checks** inside the fence that the device is admitted, the account
  is not killed, the binding is current and unexpired, and the device still publishes `session`; connection flags are
  never authority. The host hands it to that session, re-resolved by session id at delivery (never a cached node id), once per head, through its inbox or mailbox lane as a system notice, never typed. The owner reads the final record's summary (at most 4 KB) through an owner view in review-read: its own bound PR's final records only.
- *Acknowledgement.* `review-notice-ack {notice, outcome: delivered | ended}` counts only from the bound device and only
  for the outstanding `notice` of the current generation; anything else is a no-op. Head freshness is not judged: a
  notice is for its own record, and a newer head's records are new records with their own notices.
- *Edges.* No binding: nothing is sent and review-read says `ownerNotice: none`. `CLEAN` records send nothing. A notice
  never claims, arms, merges or posts; Quality still reads every record through review-read.

*Built dark:* **S5a** (`BindOwnerAsync`, `ReleaseOwnerAsync`; `review-owner` and
`review-owner-release {repository, pr, readerSession}`, answered with the caller's own view: generation, expiry and
`bound`): one owner row per PR beside its records, with its history (at most 16 holders) and readers (at most 32); every
claim, handover and verdict reads it in the same transaction, refuses a past or present owner and records a new reader; an
unreadable owner row fails the claim. A bind reads every record of the account (records are keyed by head, not PR), so a
session that holds or wrote any of the PR's records is refused even where no owner row existed yet; a pending
coordinator claim is not a read. Refused claims commit an owner expiry they saw, as owner refusals do. **S5b** (`NoticesAsync`, `AckNoticeAsync`, `ReviewNoticePush`;
`review-notice-ack {notice, outcome}`; the `reviewNotice` hello flag): the owner row keeps the notice ids acknowledged under
its generation (a new generation starts with none, at most 64); the relay pushes a PR's outstanding notices after a `NOT
CLEAN` verdict or a bind (one pass per account at a time, a trigger meanwhile folding into one more), and replays a device's
after a committed registry put has republished its sessions (again on later commits while an owner session was unpublished,
at most three times per connection, and again after a pass the store could not complete). Admission, publication, the
kill and the notice still being outstanding to that very holder are judged once the connection's send slot is held, within
five seconds, moments before the write: a notice reaches only a session that was the PR's owner at that last check (a
release in the instant before the write can still let it through), and an owner is never one of the PR's readers. Each pass reads every owner
row and record of the account. **S5c-1** (`agent-bridge-host review own`, pipe op `review.own`, docs/protocol/local-pipe.md): the owning session binds, renews or releases its own PR with its own live session credential; the request names no session. **S5c-2** (`review.notices`, docs/host-config.md; `ReviewNoticeDelivery`): the host files each owner notice in the bound session's mailbox as a system notice through MESSAGING's seam (`LiteDeliver.SystemNotices.Notify`, #7375), re-resolved by session id at filing, keyed by the record (repository, pr, head, family) so each record's notice files once; it acks `delivered` (filed or already filed) or `ended` (no such session), and nothing while filing is unavailable. The notice names the record and `agent-bridge-host review read` (pipe op `review.read`, S1b-host, CI's #7310), which reads the head as the calling session: the owner view for the owner (S5b-2). The host asks for notices only once its filing route is wired.

**Engineering's ruling (Dec 14).** A, built in order (#7336, S5a #7351, S5b #7357, then S5c, the host verb and delivery), dark and sensitive. Bind: only the owning session itself (first bind wins); release by the holder; a read-all principal only when the holder is gone. The 14-day expiry stands; closed-clears is best effort. The push carries identity only, and the owner reads the summary through its owner view. Alternative B (Quality relays by message, nothing built) was not taken.
