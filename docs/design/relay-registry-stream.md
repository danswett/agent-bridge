# Connection-owned registry subscription

Opting into `RelayClient.ConnectAsync(..., streamRegistry: true)` subscribes once,
then bootstraps the revisioned cache. A gap or buffer overflow requests another baseline;
snapshot reads never start I/O. `RegistryChanged` signals publication/invalidation.
`StartRegistryStream()` also permits idempotent activation when attaching a host reader.
Disconnect cancels pending work and fences late completions; a replacement client
has new account-scoped memory. Start and stop serialize lifecycle admission, and
start publishes its completion task before invoking subscription callbacks, so
concurrent disposal cannot miss an in-flight bootstrap. Cancellation is checked
before each baseline read. Unsupported relays expose `unsupported`, not a
legacy network-read fallback. A bootstrap or replacement baseline interrupted by a
gap, generation change or delta-buffer overflow is fetched once more without
resubscribing. The cache stays unavailable until a complete baseline plus contiguous
deltas is published. A second interruption fails explicitly rather than retrying
endlessly; malformed baselines are not retried within a bootstrap.

All `RegistryGetAsync` callers retain the 256-frame / 8-MiB accumulation budget
(the terminal `known` frame counts only when requested). Exceeding it releases the
partial response and fails that read with `registry baseline too large`; it does not
end the socket or unrelated requests. A revisioned stream's own refused, oversized, malformed
or repeatedly interrupted bootstrap no longer aborts its connection (#6395): it reports the
reason through `RegistryStreamError` and `RegistryChanged`, then subscribes and bootstraps
once more on the same socket after one second. If that fails too, registry data stays
unavailable until the next reconnect while messaging keeps the socket; ordinary listing
shows the host's retained last-known roster meanwhile, marked `connectionUnavailable`
(fleet-session-registry.md "Offline machines and the cache").
A fault from registry-stream completion does not prevent disposal from releasing
the socket; that non-fatal failure remains available through `RegistryStreamError`
without replacing a caller's earlier exception. Cancelled completion is normal shutdown.

The state lives on each connected client and disappears with that connection/node.
Host activation and presence/known-only reconciliation follow in the host cut;
presence has its own update stream, not the registry revision. Requires the relay
contract in https://github.com/danswett/agent-bridge/pull/4814 and the cache in
https://github.com/danswett/agent-bridge/pull/4813. This is not the full P0 fix.
