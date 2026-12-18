# Inbox store (a2)

Per-account SQLite custody for the runtime-neutral inbox ([contract §3-§4](../../../docs/protocol/inbox-contract.md)).
The store is **inert**: nothing references it yet. Capacity (a2b, `InboxStore.Budget.cs`): host-wide mutex, aggregate budget, WAL gate, session ceiling and protected progress; GC/retention (`InboxStore.Gc.cs`): acknowledged results are collected 24 h after settlement (contract §4).
The caller validates envelopes first (Envelope.Validate); the store re-checks only the bounds of its own rows, including the 256 KiB payload.
The store root is caller-supplied, and the §4 refusal of OneDrive, network or synced paths (store-path-synced) is not implemented yet.
The keeper journal (cut f1, `InboxStore.Keeper.cs`, `keeper_submissions`) keeps one row per operation; its submit begins only under the dispatcher's live claim (§7.4).
