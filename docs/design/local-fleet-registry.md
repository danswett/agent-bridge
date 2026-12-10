# Host-local fleet reads

Each authenticated host connection publishes immutable registry/presence views from the revisioned relay stream; queries do no I/O, reuse-timer waits or writer-cache locking.
Presence reconciles known-only/offline names without inventing sessions or reviving expired records. Disconnect/gap refuses; account replacement clears history.
An observed gap or publication failure permanently fences earlier captures from completion, even after the same connection and stream generation recover. Healthy ordinary delta/presence updates preserve usable immutable nonfresh captures; new captures after successful recovery work normally.
Duplicate host IDs in either online or known presence refuse publication without escaping the receive callback. The refusal exposes no duplicate ID; repairing presence permits new captures, never completion of a pre-failure capture.
`fresh: true` requires the captured view to match the connection's latest registry and presence snapshots; `fleet.list`/`fleet.find` check again at reply completion and refuse publication lag. It triggers no network read, waits for no update and proves no relay observation after the request arrived. A send-time name check has only this local-publication guarantee, not an atomic rename/send fence.
Paging retains that same view. A cursor's own `fresh: true` can therefore refuse after an ordinary delta even if a nonfresh continuation would work; that completion refusal discards the held pages, and the caller must request a new first page. The 15-second monotonic cursor lifetime is checked again inside the snapshot completion fence, after entering the account gate.
Membership, 60-second liveness, monotonic 24-hour history and completion fences apply; caching never grants verification.
Projection, including paging, precedes the narrow completion gate. State is per-process, rebuilt on reconnect/node loss. Relay deployment and disposable-Azure latency/concurrency proof remain separate.

Exact-id lookups use a fleet-wide node/UUID index built with each immutable publication.
Hits project candidate machines and truncated-machine fallback rows; misses retain all
in-scope machines so unavailable evidence cannot become authoritative absence.
Duplicate matches remain ambiguous. Expiry, missing/gapped views and completion fences
still refuse. Custom scoped roster readers
without an index retain their existing read path. Bootstrap/resync remains owned by the
connection's single stream task, never by lookup callers.

Exact-ID queries require the latest local publication through completion. A complete, fresh, verified or own-account registry with no live match reports `notFound`, including an ended ID.
Empty/unverified registries, offline/missing/stale machines and uncertain matching session evidence report `lookupUnavailable`; truncation retains `incomplete`.
The host retries transient registry/publication, signed-in connection gaps and I/O failures after 1, 2 and 4 seconds (seven seconds of injected/cancellable delay, at most four attempts), not a 30-second outage guarantee.
Publication lag exhausts as `registryIncomplete`, other outages as `lookupUnavailable`. The signed-in account is pinned before a connection gap; recovery cannot change accounts.
Sign-out, authority/account refusals and unsupported registry-stream capability are not retried; the actionable `unsupported` refusal is preserved.
Each ID query writes one text/token-free `host.log` line, `fleet.find outcome=<found|notFound|unavailable|registryIncomplete|ambiguous>`, after completion or final failure; unverified matches log `unavailable`.

**Deployment order:** deploy the [PR #4814 relay](https://github.com/danswett/agent-bridge/pull/4814) advertising `registryStreamV1` before activating this host path. Without it, fleet list/find, Lite roster reads and registry-dependent named sends refuse with `unsupported`, naming the missing capability and directing deployment of a compatible relay before host fleet-read activation, without a per-query fetch fallback. This note is a prerequisite, not deployment evidence.
