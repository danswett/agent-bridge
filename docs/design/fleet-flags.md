# Fleet flags (#6873)

**Status: slices 1a, 1b and 2 (record, person-only set, host enforcement, host-to-host propagation, the app control and each host's read).** Owner ruling on #6873: the fleet-wide messaging off switch becomes a
fleet flag the owner flips in the app, honoured by every host. It replaces the fleet tools' GitHub variables `FLEET_MESSENGER` (messaging
off) and `FLEET_RELAY_MSG` (relay transport off), kept as two named fields. It fails closed, and "on" never lifts a local kill.

## Record (v1)
`fleet-flags.json` in the profile folder: `{"v":1,"version":N,"messaging":"on"|"off","relay":"on"|"off","setAt":"<ISO time>","origin":"<32-hex device ID>"}`.
`version` is an integer from 1 to 2^53-1, one above the last one this host read, wrote or applied (a set past the last fails and writes nothing); each set replaces the file whole (temp file, then move)
under a per-profile mutex. Extra fields are ignored; a different `v` is unknown. The host reads the file afresh on every check, with no cache.
- Confirmed absent (file or directory not found), and none seen in this run: no restriction (both on). Any other read failure is not absence.
- Unreadable, malformed, unknown `v`, not a file, or gone after one was read or written in this run: both **off** until a valid record is written.

## Semantics and enforcement
`FleetMode` (src/AgentBridge.Host/Lite/FleetFlags.cs) wraps `LiteKill` as the host's one `ILiteMode`: `On = LiteKill.On && messaging`,
and `RelayOn = LiteKill.On && messaging && relay`, both read from one snapshot of the record. Kill, epoch and turn-off calls go to `LiteKill` alone, so the flag can never lift a kill (LiteKill stays the
dominant hard stop). Program.cs gives `FleetMode` to every gate that took `LiteKill`: the lite sender (before signing, after signing, and its
mid-flight watch, which cancels a send in flight as unconfirmed), the receiver and lane delivery (`messaging` off: no agent messaging sends
or deliveries), the remote fleet launch and end receivers (refused `kill-switch`, as for a kill: the flag is the fleet messaging-transport switch), the
remote-launch sender, auto-launch and the messaging roster. `relay` off refuses a send to another host (outcome `off`, send exit 1); a
same-host delivery does not need it, and remote launch and end read `messaging` only. Every `agent-bridge-host send` busy retry is a fresh `agent.send`, so each attempt reads the flags
again. No new wire codes. The MCP setup at host start still reads `LiteKill.IsOn` only.

## Authority
Set only through `fleet.flags.set` on the local pipe: the uncredentialed app, or the person's own host command line
(`agent-bridge-host fleet flags set --messaging on|off --relay on|off`); agents, scripts, credentialed and remote callers are refused
`person-only`. `agent-bridge-host fleet flags [--json]` shows the record without the host. This is **not** a cryptographic person signature:
no production person signer exists in the app today. Propagation is host-attested between trusted same-account hosts, like
`agent.lite.kill`, so a compromised same-account host could change the flag; LiteKill remains the stop the flag can never lift.

## Propagation (slice 1b)
Peer op `agent.fleet.flags` (host role only, RemoteAuthorization), data the whole v1 record. On its own 5 s loop, apart from the kill push so a slow flag peer never delays a kill, the running
host sends its current valid record (never the default or an unreadable one) to each host the relay lists as present on the account and
remembers, per peer, the record that peer acknowledged; a peer that leaves presence is forgotten, so on reconnecting it is told again.
The receiver takes it only on LiteKill's rule (`LiteChannel.Untrusted`: a present same-account host whose channel key hashes to its id;
otherwise `applied:false`), parses it with the file's strict reader (malformed: error, nothing changes), and writes
it unchanged through `FleetFlags.Apply` (same lock, watermark and seen mark as a set, no new version) only when it is newer: higher
`version`, or equal and greater `origin` (ordinal), against the greatest (version, origin) this host has read, set or applied, so a corrupted record cannot be rolled back. It
answers `{applied, version, origin}` for its record after; the sender counts the peer told when that is not older than what it sent.
Received records are not forwarded as such, but each host pushes its own current record, so a record spreads hop by hop and every pair
of connected hosts ends on the same, greatest record; a host that was offline learns it from any peer that has it. A received record
never touches LiteKill: "on" lifts only a flag-caused off, and "off" applies to the next check of every gate.

## The app and each host's read (slice 2)
Settings > Fleet flags in the Windows app sets both fields through `fleet.flags.set` on this machine's pipe (the app is the
uncredentialed person caller); the switches start from what this host reads. Below them, one line per machine the app shows: what
that host's own hello says, `machine.fleetFlags` = `{state, version, messaging, relay, origin?}` (`FleetFlagsRead`), read afresh from
its record for each hello and each 10 s `hello.changed` look, so a change (a set, a peer's record applied, a record turned
unreadable) is told to every channel that asked, through the relay for other machines. `state` is `set`, `unset` (no record ever:
both on, version 0) or `unreadable` (both off, version 0); the app shows a switch on only for `set`/`unset` and `on`, so a
fail-closed or unknown read shows off. It is never inferred from what was sent: a host that has not taken the record yet still says
its older version. A host from before slice 2 says nothing and shows "does not say"; a machine not connected shows what it last said,
marked so. The field is additive (older clients ignore it) and versioned by the record's `version`, not a capability.
The Apple apps do not show it yet.

## Rollout
Slice 2 (the app control and each host's read) has shipped; the fleet tools still read their GitHub variables.
The fleet tools keep their `FLEET_MESSENGER`/`FLEET_RELAY_MSG` gates until every caller reads the flag; `FleetMessenger.psm1` and
`FleetRelay.ps1` are deleted only after that.
