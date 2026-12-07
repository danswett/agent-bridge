# Agent executable discovery

The [host launch path](host-launch.md) uses `AgentLocator` to find an installed CLI.
Its PATH-directory snapshot is cached for **one elapsed minute**, starting with
the first lookup. The next lookup at or after 60 seconds re-reads the process PATH
and, on Windows, the user and machine registry PATHs. There is no background timer.
A clock correction, forward or backward, does not shorten or extend this interval.
`Refresh()` invalidates the snapshot immediately; the next lookup rebuilds it.
`ChildPath()` uses the same snapshot.

Only the directory list is cached: executable files in those directories are
checked on every lookup. A configured executable path remains authoritative;
if it is missing or unsupported, discovery does not select another executable.
Search order, installer fallbacks, permissions and launch defaults are unchanged.

`AgentLocatorTests` checks both directions of wall-clock correction with a fake
clock and synthetic executable files. No installed CLI or host is started.
