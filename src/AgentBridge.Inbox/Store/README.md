# Inbox store (a2)

Per-account SQLite custody for the runtime-neutral inbox ([contract §3-§4](../../../docs/protocol/inbox-contract.md)).
The store is **inert**: nothing references it yet. Admission has **no capacity enforcement** (no host budget, WAL gate, session ceiling or protected progress) until cut a2b.
The caller validates envelopes first (Envelope.Validate); the store re-checks only the bounds of its own rows, including the 256 KiB payload.
The store root is caller-supplied, and the §4 refusal of OneDrive, network or synced paths (store-path-synced) is not implemented yet.
