# Delivery handoff window

Part of https://github.com/danswett/agent-bridge/issues/4877.

The existing six-agent-handoffs-per-target rolling minute is measured with
`TimeProvider.GetTimestamp` and `GetElapsedTime`, not the wall clock.
A backward UTC correction cannot strand an accepted backlog until UTC catches
up; a forward correction cannot make handoff slots expire early. Each spent
slot expires at exactly one elapsed minute. Availability reads spend nothing,
and other targets keep independent windows.

`TargetTypingRate` remains the shared in-memory host-run limiter used by the
lane scheduler and legacy delivery path. Agent-containing batches spend one
slot; this changes neither message admission nor batch ordering, authority,
priority, final typing fences or delivery acknowledgement. Message timestamps
and displayed ages keep their existing wall-clock semantics.

This state runs with each host, is not persisted or shared between hosts, and
starts empty with a new host run. No other node inherits a departed host's
window. Existing protected payload/journal recovery remains separate.

Fake-clock tests independently change UTC and elapsed time, keep 51 accepted
messages pending before the minute ends, then verify one authenticated batch
drains them at the boundary. This is not live-host or fleet-load qualification.
Backlog propagation, alarms, retention/coalescing and role addressing remain
separate work.
