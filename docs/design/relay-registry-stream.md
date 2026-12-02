# Connection-owned registry subscription

Opting into `RelayClient.ConnectAsync(..., streamRegistry: true)` subscribes once,
then bootstraps the revisioned cache. Only a detected gap requests another baseline;
snapshot reads never start I/O. `RegistryChanged` signals publication/invalidation.
`StartRegistryStream()` also permits idempotent activation when attaching a host reader.
Disconnect cancels pending work and fences late completions; a replacement client
has new account-scoped memory. Unsupported relays expose `unsupported`, not a
legacy network-read fallback. Baselines are bounded to 256 frames / 8 MiB; malformed,
refused or oversized bootstraps abort this connection rather than retrying endlessly.
A fault from registry-stream completion does not prevent disposal from releasing
the socket; that non-fatal failure remains available through `RegistryStreamError`
without replacing a caller's earlier exception. Cancelled completion is normal shutdown.

The state lives on each connected client and disappears with that connection/node.
Host activation and presence/known-only reconciliation follow in the host cut;
presence has its own update stream, not the registry revision. Requires the relay
contract in https://github.com/danswett/agent-bridge/pull/4814 and the cache in
https://github.com/danswett/agent-bridge/pull/4813. This is not the full P0 fix.
