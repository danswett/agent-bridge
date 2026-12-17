# Fleet launch offers

The optional `launch` member of a signed session-registry record is metadata, not
launch authority. Relays advertise `rosterLaunchOffersV1`; publishers omit the
member for older relays and when `fleet.share` is off. Existing credential scopes,
person-issued grants, policy, admission and dispatch checks are unchanged.

```json
{"v":1,"launchRequest":true,"agents":[{"id":"copilot","models":["gpt-6.1-sol"],"efforts":["high"],"contexts":[]}],"workspaces":[{"label":"repo","isolate":true}]}
```

The object is at most 4 KiB UTF-8, with no duplicate/unknown members. Agent IDs
are unique known launchers; each tuning list has at most 64 unique validated
values. There are at most 64 unique isolated workspace labels, at most 120
characters each, without controls, format characters or path separators/colons.
No paths, executable names, extra arguments, profiles, resumables, trust questions,
prompts or credentials are published. Profile-requiring launchers are omitted.
`launchRequest` reports native launcher availability, never permission to launch.

An optional `"seatRoles":true` (present only as `true`) says the host opens the
catalog role seat a fleet launch names in `seatRole`. Relays that accept it
advertise `rosterLaunchSeatRolesV1`; an older relay refuses the whole record, and
an older reader drops the machine's offers, so publishers add it only when the
relay advertises it. Publishing stays dark until an SRE-confirmed reader floor.
A caller sends `seatRole` only to a target whose offer carries it.

The native producer reuses launcher tuning without session-history or Agency-profile
scans; workspace probes apply the native existence/system-folder checks. Discovery
and availability probes run single-flight off the publication path. Metadata is
cached for at most 20 seconds from before discovery; cold, pending, expired or
failed discovery reports unavailable with no choices. Failure diagnostics contain
only the exception type, with retries no sooner than 20 seconds after failure.
Cached availability is not a live readiness promise; native admission still applies.
Oversized/invalid offers are omitted with a deduplicated fixed diagnostic,
never partially advertised. The signed record uses the relay's negotiated 96 KiB
budget, or exactly 16 KiB without advertising ([negotiation](roster.md#negotiated-registry-caps)); offers
are removed with a diagnostic before any session rows would be evicted for them.

Offers travel inside the existing account-scoped registry records, so bootstrap,
ordered deltas, connection/account/gap fences, offline/removal and 60-second
liveness are the same as for session lookup. They have no separate cache, watcher,
transport, persistent home or per-query relay fetch. Each connected host holds
its own in-memory copy; leaving clears availability, and reconnect rebuilds it.
Native readers require the local-registry work in
[P0 lookup](https://github.com/danswett/agent-bridge/issues/4801).
The PWA accepts this optional opaque extension inside the original signed bytes,
but never projects its choices or availability into session rows or launch authority.
The typed machine view also suppresses offers whenever an offline, stale or
expired-history copy clears `Online` or `HasRegistryRecord`; copied metadata
cannot bypass those availability flags.

## Native read

`agent-bridge-host fleet options --target <host-device-ID> --json` uses the existing
`AGENT_BRIDGE_TOKEN`, `hello`, `agent.hello`, then `fleet.list` with
`{"launchOptions":"<exact-device-ID>","fresh":true}`. No new script operation,
credential fallback, HA read or launch call is involved. Optional `--profile`
selects the local host profile, not a launch profile; names never route.

The host uses the same account-scoped local snapshot and completion fence as
lookup, plus credential revalidation. Unknown, duplicate, offline, stale,
unavailable or missing offers refuse; unrelated list responses are unchanged.
For a local target, native availability and the existing busy hold are rechecked
after the registry read. Unknown readiness refuses; no busy/trust text is published.
Success is `{"result":"found","machine":"<id>","launch":{...}}`.
Usage errors exit 2, refusals 5, transport/invalid-response errors 6. JSON failures
carry closed `result`, `stage`, `reason` fields and never error text or paths.
## Can run (the Fleet page)

`fleet.list` with exactly `{"canRun":true}` (optionally with `fresh`) answers what each online machine's host
lists it can run, for the Fleet card's Can run section ([ui.md](../design/ui.md) §6.6.1 rule 4, #7654), from
the signed offers in the roster only:
`{"machines":[{"machine":"<id>","agents":[{"id","models","efforts","contexts"}],"observedAt":"<record at>","stale"?:true}]}`.
Paged so every answer fits one transport message (offers are up to 4 KiB each): a cut page carries `"next":"<last machine id>"`, and `{"canRun":true,"cursor":"<that id>"}` reads the machines after it; no `next` means the last page. Each page is read afresh, so a machine may come or go between pages. Agents and their lists are exactly the offer's, in its order; workspaces are never included. A host whose launch
requests are off is still listed (this is what it can run, not a launch). `stale` is present when the record is
older than the roster's 60-second live window. A machine that is offline, has no record of its own, or has no or
an invalid offer is absent: its Can run is not reported. Nothing here grants a launch; a launch still reads
`launchOptions` for its host. Any other member, or `canRun` not `true`, is refused before the registry is read
(`refused: fleet.list canRun takes only canRun: true, and the cursor its last page gave`).
