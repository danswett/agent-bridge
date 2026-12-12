# Fleet flags (#6873)

**Status: slice 1a (record and host enforcement); the person-only set path ships in the next slice.** Owner ruling on #6873: the fleet-wide messaging off switch becomes a
fleet flag the owner flips in the app, honoured by every host. It replaces the fleet tools' GitHub variables `FLEET_MESSENGER` (messaging
off) and `FLEET_RELAY_MSG` (relay transport off), kept as two named fields. It fails closed, and "on" never lifts a local kill.

## Record (v1)
`fleet-flags.json` in the profile folder: `{"v":1,"version":N,"messaging":"on"|"off","relay":"on"|"off","setAt":"<ISO time>","origin":"<32-hex device ID>"}`.
`version` is a positive integer, one above the last one this host read or wrote; each set replaces the file whole (temp file, then move)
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
The next slice adds the only way to set it: a person-only op on the local pipe (the uncredentialed app, or the person's own host command line
through `agent-bridge-host fleet flags set`), refused to agents, scripts, credentialed and remote callers. This is **not** a cryptographic person signature:
no production person signer exists in the app today. Propagation (slice 1b) will be host-attested between trusted same-account hosts, like
`agent.lite.kill`, so a compromised same-account host could change the flag; LiteKill remains the stop the flag can never lift.

## Rollout
Slice 1b pushes the record between same-account hosts (highest version wins). Slice 2 adds the app control and per-host confirmation.
The fleet tools keep their `FLEET_MESSENGER`/`FLEET_RELAY_MSG` gates until every caller reads the flag; `FleetMessenger.psm1` and
`FleetRelay.ps1` are deleted only after that.
