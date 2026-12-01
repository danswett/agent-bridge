# Host-local fleet reads

Each authenticated host connection publishes immutable registry/presence views from the revisioned relay stream; queries do no I/O, reuse-timer waits or writer-cache locking.
Presence reconciles known-only/offline names without inventing sessions or reviving expired records. Disconnect/gap refuses; account replacement clears history.
`fresh: true` requires fully published views. Membership, 60-second liveness, monotonic 24-hour history and completion fences apply; caching never grants verification.
Projection, including paging, precedes the narrow completion gate. State is per-process, rebuilt on reconnect/node loss. Relay deployment and disposable-Azure latency/concurrency proof remain separate.
