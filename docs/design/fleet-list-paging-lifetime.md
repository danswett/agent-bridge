# Fleet list paging snapshot lifetime

Part of [the paging follow-ups](https://github.com/danswett/agent-bridge/issues/4828)
and [the roster epic](https://github.com/danswett/agent-bridge/issues/5040).

The serving host retains at most one paging snapshot per protocol connection.
Its 15-second lifetime starts when the first page passes the account/credential
completion fence, using the host's monotonic clock. A one-shot timer releases
the raw roster and projected pages at expiry even if the caller never asks for
another page. Cursor reads retain their existing expiry and completion checks.

Replacing a snapshot or refusing its completion disposes its timer. An old
timer cannot remove a replacement snapshot. Timer state holds only a weak
connection reference, so it does not extend the connection's lifetime.
Snapshots are memory-only: connection collection or host departure loses them,
and the caller must request a new first page from a serving host.

Account-gate duration and the repeated full machines list on each page remain
separate follow-ups; this slice changes neither packing nor the wire format.
