# Host-local fleet reads

Each authenticated host connection opts into the revisioned registry stream.
Registry and presence events publish immutable typed views; readers only project
those views, without network I/O, a reuse timer, or the writer's parse/cache lock.
Presence reconciles names, offline and known-only hosts without inventing sessions
or overriding an expired registry record. Disconnect/gap refuses; account replacement
discards history. State is local process memory, rebuilt on a new connection/node.

`fresh: true` requires the latest fully published local stream/presence view,
refusing an in-progress publication rather than issuing a hidden full fetch.
Membership, 60-second record liveness, monotonic 24-hour history and completion
authorization fences remain; records do not become verified through caching.
Response projection is outside the narrow authorization-completion gate.
Disposable-Azure latency/concurrency proof and relay deployment remain separate.
