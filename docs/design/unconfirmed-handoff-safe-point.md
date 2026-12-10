# Later messages after an unconfirmed handoff

Part of https://github.com/danswett/agent-bridge/issues/728.

This supersedes the session-wide `Unconfirmed` latch described in
`docs/message-delivery.md`.

An unconfirmed handoff belongs to the handed-off UUIDs, not the target session.
The scheduler removes those items when it reserves their handoff and records
their uncertain outcome in the journal. Reoffering a bound UUID returns that
outcome; the pump must not replay it or permanently block the target.

Later pending items take the ordinary dispatch path: refresh the target screen,
require a positive safe point, and repeat the existing account, process,
authority, composer and final-send fences. A busy turn still waits; this change
does not enable steering or native queue submission. Global journal or worker
uncertainty still stops the pump for the host run.
The composition reads the delivery gate's existing failed-worker proof: unknown,
running or faulted proof stops every target even when the replier returns an
ordinary unconfirmed result; positively proven exit does not add a new stop.

The pump runs on the target host and adds no persistent state or fixed machine
dependency. If that host leaves, existing protected queue/journal recovery rules
apply: only authenticated never-handed-off items may resume on that host;
possibly handed-off UUIDs never become fresh submissions. This slice does not
add cross-host recovery, ended-target retirement or handoff reconciliation.

Fake-only tests cover Lite allow-all admission after forced-ask refusal, idle
and busy targets, offers arriving during an unconfirmed handoff, pump
replacement and UUID reoffers. They are not live-host delivery evidence.
