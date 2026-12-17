# Roster heartbeat freshness

Part of [roster lookup availability and freshness](https://github.com/danswett/agent-bridge/issues/6308),
slice B. This does not change lookup retries, stale-session serving or action authority.

The relay's machine-roster writer now refreshes connected hosts every 20 seconds by
default, matching the unchanged-content publication heartbeat. Its five-second scan
and 30-second per-account write throttle remain unchanged. With a healthy writer
and store, sightings on the owning relay and in storage stay within 60 seconds
without reconnects or session changes. Offline machines do not acquire new sightings.
Storage failures, scan delays or explicit interval overrides can exceed that bound.
Accounts with online hosts now write approximately every 30 seconds instead of
every ten minutes; conditional-write conflicts and cross-replica presence updates
can also increase. Periodic storage re-reads use a separate ten-minute `ReadInterval`
so reader-only accounts do not acquire heartbeat-frequency storage reads.
Stored-history readers on other replicas do not gain a 60-second bound.

An accepted online `registry-changed` frame also carries relay-generated `lastSeen`
receipt metadata. Without it, stream clients retained the initial baseline time
through every heartbeat. This timestamp comes from the relay clock, not the
publisher's `at`; the record and its signature remain untouched. Offline and removed
changes do not invent a fresh sighting. Completeness, expiry, sequence, signature,
account and credential fences are unchanged.

The writer and stream run on each relay replica. Machine history stays in the
existing account roster store; streaming state stays in account-scoped relay and
connection-scoped client memory. Losing a replica follows the existing reconnect,
baseline and conditional-write merge paths; no machine is a designated coordinator.

Fake-clock tests cover the writer cadence, write throttle, offline history and the
relay delta -> client cache -> host machine JSON path without a new baseline.
No live host, sockets or network are needed.
The stream's injectable clock defaults to the system clock. Passing the hub's
configured clock requires the excluded `RelayHub.cs` seam and remains follow-up
for fake-clock hub tests; this slice exercises the stream and host cache directly.

The older ten-minute statement in `docs/protocol/roster.md` is superseded here.
That file is excluded from this carve because
[the signed app update slice](https://github.com/danswett/agent-bridge/pull/6227)
owns it; its owner must fold in the 20-second default.
