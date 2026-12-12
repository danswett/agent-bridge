# Inbox store (a2)

Per-account SQLite custody for the runtime-neutral inbox ([contract §3-§4](../../../docs/protocol/inbox-contract.md)).
The store is **inert**: nothing references it yet. Admission has **no capacity enforcement** (no host budget, WAL gate, session ceiling or protected progress) until cut a2b.
