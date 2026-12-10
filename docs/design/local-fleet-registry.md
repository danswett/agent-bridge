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
Only candidate machines and truncated-machine fallback rows enter liveness, membership
and own-account projection; duplicate matches remain ambiguous. Expiry, missing/gapped
views and fresh-completion checks retain the same refusals. Custom scoped roster readers
without an index retain their existing read path. Bootstrap/resync remains owned by the
connection's single stream task, never by lookup callers.

**Deployment order:** deploy the [PR #4814 relay](https://github.com/danswett/agent-bridge/pull/4814) advertising `registryStreamV1` before activating this host path. Without it, fleet list/find, Lite roster reads and registry-dependent named sends refuse with `unsupported`, naming the missing capability and directing deployment of a compatible relay before host fleet-read activation, without a per-query fetch fallback. This note is a prerequisite, not deployment evidence.
