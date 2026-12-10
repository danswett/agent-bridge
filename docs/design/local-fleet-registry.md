# Host-local fleet reads

**Pending split implementation:** Registry recovery, incremental reduction and
authoritative exact-ID lookup changes below are staged from
[PR 6605](https://github.com/danswett/agent-bridge/pull/6605), not shipped by this docs-only slice.

Each authenticated host connection publishes immutable registry/presence views from the revisioned relay stream; queries do no I/O, reuse-timer waits or writer-cache locking.
Presence reconciles known-only/offline names without inventing sessions or reviving expired records. Disconnect/gap refuses action/fresh reads; ordinary listing may retain same-account display history, while account replacement clears it.
An observed gap or publication failure permanently fences earlier captures from completion, even after the same connection and stream generation recover. Healthy ordinary delta/presence updates preserve usable immutable nonfresh captures; new captures after successful recovery work normally.
Duplicate host IDs in either online or known presence refuse publication without escaping the receive callback. The refusal exposes no duplicate ID; repairing presence permits new captures, never completion of a pre-failure capture.
`fresh: true` requires the captured view to match the connection's latest registry and presence snapshots; `fleet.list`/`fleet.find` check again at reply completion and refuse publication lag. It triggers no network read, waits for no update and proves no relay observation after the request arrived. A send-time name check has only this local-publication guarantee, not an atomic rename/send fence.
Paging retains that same view. A cursor's own `fresh: true` can therefore refuse after an ordinary delta even if a nonfresh continuation would work; that completion refusal discards the held pages, and the caller must request a new first page. The 15-second monotonic cursor lifetime is checked again inside the snapshot completion fence, after entering the account gate.
Membership, 60-second liveness, monotonic 24-hour history and completion fences apply; caching never grants verification.
Projection, including paging, precedes the narrow completion gate. Live authority is rebuilt on reconnect/node loss. The bounded, profile-local [reader checkpoint](fleet-session-registry.md#offline-machines-and-the-cache) restores only stale display rows and replay order, never routing authority; new baselines still validate/replay completely before replacement. Relay deployment and disposable-Azure latency/concurrency proof remain separate.

Exact-id lookups use a fleet-wide node/UUID index built with each immutable publication.
Hits project candidate machines and truncated-machine fallback rows; misses retain all
in-scope machines so unavailable evidence cannot become authoritative absence.
Duplicate matches remain ambiguous. Expiry, missing/gapped views and completion fences
still refuse. Custom scoped roster readers
without an index retain their existing read path. Bootstrap/resync remains owned by the
connection's single stream task, never by lookup callers.

Exact-ID queries require the latest local publication through completion. A complete,
fresh, verified or own-account registry with no live match reports `notFound`, including
an ended ID. Empty/unverified registries, missing/stale records and uncertain matching
session evidence report `lookupUnavailable`; truncation retains `incomplete`.
Authoritative absence requires complete evidence for every in-scope machine.
A fresh, complete online registry cannot prove absence while an offline bystander
remains in scope: an unknown or ended ID still exhausts the bounded retries as
`lookupUnavailable`, never `notFound`. Authoritative offline-absence evidence is
a follow-up slice; this change deliberately preserves the conservative fence.
The host retries transient registry/publication and I/O failures after
1, 2 and 4 seconds (seven seconds of injected/cancellable delay, at most four attempts).
Publication lag exhausts as `registryIncomplete`, other outages as `lookupUnavailable`.
Authority/account refusals and unsupported registry-stream capability are not retried.
Signed-in reconnect gaps also use that backoff: the lookup pins the current sign-in
account even when no connection exists yet. Only that typed reconnect failure is
transient, not arbitrary `notConnected` refusals. A later account switch, sign-out,
kill or credential revocation refuses before another account's records can be read.
The `unsupported` refusal is preserved. This bounded recovery does not promise to
cover a 30-second outage. The 30-second-blip test required by
[6308, done-when 4](https://github.com/danswett/agent-bridge/issues/6308) remains
an open implementation requirement; this docs-only slice neither meets nor relaxes it.
Each ID query writes one text/token-free `host.log` line,
`fleet.find outcome=<found|notFound|unavailable|registryIncomplete|ambiguous>`, after
completion or final failure; unverified matches log `unavailable`.

**Deployment order:** deploy the [PR #4814 relay](https://github.com/danswett/agent-bridge/pull/4814) advertising `registryStreamV1` before activating this host path. Without it, fleet list/find, Lite roster reads and registry-dependent named sends refuse with `unsupported`, naming the missing capability and directing deployment of a compatible relay before host fleet-read activation, without a per-query fetch fallback. This note is a prerequisite, not deployment evidence.
