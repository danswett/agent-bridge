# Pure fleet placement recommendation

`FleetPlacement.Recommend` is an isolated, in-memory policy with no grant or
effect authority. `fleet launch --target auto` calls it through `FleetAutoLaunch`.
Tracking: [placement](https://github.com/danswett/agent-bridge/issues/4911),
part of [beta fleet exit](https://github.com/danswett/agent-bridge/issues/4859).

The caller attests roster completeness and supplies each opaque exact device ID
paired with one `FleetLoadRecord` and complete eligibility facts for the same ID.
`FleetLoadRecord.Machine` is display-only, never an identity lookup. Missing,
duplicate (ordinal) or mismatched bindings and incomplete facts refuse the entire
recommendation. Offline, held, unproved settings/workspace eligibility, stale or
unknown load exclude that candidate. Eligibility and load timestamps both use
the caller's positive `FleetLoadLimits.MaxAgeSeconds`, inclusive at the boundary;
any future timestamp is excluded with zero tolerance.

The rule comes from the merged Fleet
[load register](https://github.com/danswett/slipgates-fleet/blob/e8665e29b95e3ba75c4736446283e0fcea8046ae/docs/pipeline-rules.md#L122)
and [Nov 18 owner decision](https://github.com/danswett/slipgates-fleet/blob/e8665e29b95e3ba75c4736446283e0fcea8046ae/docs/owner-decisions.md#L607),
not the proposed HA selector. Full means queue average / positive logical cores
**greater than one**. Rank ascending by that ratio, finite CPU percent (0..100),
nonnegative known session count, then ordinal device ID. Unknown, negative or
nonfinite required data excludes a candidate; null sessions never become zero.
Other generic load limits are deliberately ignored, including `NullFails`;
generic evaluators and final host admission are unchanged.

The host probes its account's present hosts and itself over authenticated host
channels (`fleet.placement`), sharing only machine totals and eligibility, never
prompts, paths or per-session data.
An authenticated presence snapshot must remain current through recheck; absent,
disconnected or changed rosters refuse `target-offline`, even for local selection.
Existing sampler readings, discovery holds, new-launch capabilities and current
policy supply the evidence. Unavailable launchers and pending trust or permission
questions exclude a host before ranking. Probes include the requested profile
and permissions; Agency profiles must intersect offered and inbound profiles,
and `allowAll` requires inbound permission. Final grant admission is authoritative.
Capability queries skip resumable-session discovery and honor the probe's
30-second cancellation deadline, including for local observation. Local probes run off
the caller so synchronous launcher or workspace lookups cannot hold up the deadline.
Local discovery is single-flight across incoming probes and auto placement: a timed-out
worker keeps its slot until it exits, and another probe refuses busy. Host shutdown
cancels discovery and disposes the adapter by draining that worker. Synchronous OS
lookups cannot be forcibly interrupted; disposal waits for them to return.
Disabled load sharing
means unknown load. The adapter rechecks the chosen exact ID before dispatch
with a 15-second freshness window. Peer sample age uses its own clock plus the
full round trip on the source clock. Missing evidence refuses closed.

A separate placement request-store fence precedes observation, isolated from
ordinary launch capacity. Live launch-subject checks and a six-per-minute
per-caller observation budget precede allocation; refusal audits are throttled.
Repeating an auto request,
including after an uncertain launch or restart, refuses `duplicate-id` rather
than re-placing it. The source's audit ledger records the selected target and
placement reason before dispatch; the launch result returns `target` and
`placementReason`. Refusal audits retain the actual refusal code separately from
the selection explanation. Grant, cap, trust and dispatch checks remain unchanged. A
refusal never triggers another candidate or HA fallback.

## Host build compatibility

For [old-host detection](https://github.com/danswett/agent-bridge/issues/5899),
`fleet list` shows each host's existing `health.hostVersion`, the minimum build,
and `compatible`, `outdated` or `unknown` in text and JSON. The connected source
host's build or the CLI's own build, whichever is newer, is the conservative
minimum for its verb set; automatic placement uses its own executing build.
If the source hello omits its build or supplies an unreadable one, listing uses
the CLI baseline and warns on stderr that the source host build is unknown.
Release versions compare numerically, treating
three-component versions as revision zero and ignoring build metadata; a
prerelease is below the corresponding stable release. Development builds keep
their development version and do not establish release-feature parity.

Automatic placement reads the current account-scoped registry before probing
and again before dispatch. A remote host with a fresh, verified build below the
minimum is skipped before its placement verb is called; the selected host's build
is rechecked after its final placement probe, and becoming outdated refuses
without replacement. The source host's executing
build is known directly. Missing, stale or unverifiable build evidence is
explicitly `unknown`, with a warning, not invented compatibility or authority.
Warnings name the exact host ID, observed version (or `unknown`) and minimum in
the host log; `placementReason` retains one bounded warning, including on an early
probe refusal or timeout. A registry that is
not ready or is publishing an update also warns that remote builds are unknown;
account, connection, membership and kill-switch refusals are never downgraded.
Existing grants, trust, capacity, freshness
and uncertainty gates still apply. No roster, probe or launch wire fields change;
this does not update or restart any live host.
