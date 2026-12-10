# Native roster job deadlines

Part of [scheduled-task retirement](https://github.com/danswett/agent-bridge/issues/4951).
This tightens the existing [native local roster projection](fleet-session-registry.md#native-local-roster-projection);
it does not replace another task or introduce a generic scheduler.

The serving host's opt-in `RosterSnapshotJob` keeps its 30-second cycle budget.
Cancellation still interrupts an awaited read, including one that ignores its token.
Timer callback delivery alone cannot enforce expiry: after suspension or delayed
callback dispatch, a read may finish before the cancellation callback executes.
The job therefore checks monotonic elapsed time after the read and again inside
the account/membership completion fence, immediately before starting publication.
At 30 seconds or later it refuses the result, preserves the previous snapshot,
cleans up any temporary file and logs `refused (TimeoutException)`. It does not
replay the attempt. Existing cancellation and uncertain-write handling remain.

The job can run on any opted-in serving host. Its timestamps and pending read are
process-local; the JSON output is a disposable local cache, never registry authority.
When that host leaves, no in-process timer can observe the outage; consumers still
apply the existing freshness rule and off-host observation remains independent.
Restart starts a fresh cycle, not a replay of retained work.

Fake-clock tests advance monotonic time without firing timers, exercising expiry
both before projection and at the completion fence, plus successful publication
just below the deadline. They do not suspend a machine or touch live registrations.
Consumer migration, task/launcher retirement, durable-state disposition, generic
ownership/revocation and product-only disposable-Azure-VM acceptance remain separate.
