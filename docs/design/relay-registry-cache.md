# Connection-owned registry cache

`RelayRegistryCache` lives only in the authenticated connection's process memory,
never a named-machine singleton. Disconnect invalidates leases and rows; a
replacement connection/account constructs a fresh cache and bootstraps again.
`Snapshot` is an immutable, lock-free published reference, null while unavailable.
Writers validate a complete revisioned baseline and replay bounded in-flight
deltas in receive order; a gap fails closed and raises `ResyncNeeded` outside the lock.
The cache does no I/O, scheduling, throttling or host record verification.
This pure state slice is inactive until transport lifecycle and host wiring land;
it is not the complete fix for https://github.com/danswett/agent-bridge/issues/4801.
