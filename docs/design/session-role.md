# Session role in the fleet roster (#4745)

Status: slice S2, the `sessionRole` field, is what is built. S1 (the fleet end tool that reads it) and S3 (sending it at
launch) are not: the end conditions below are their design, and nothing in this repository enforces them yet.

## The invariant

A role may only ever refuse, never allow: a same-user-writable field must be able to block and never to unlock. An end is allowed only when the id matches the roster row, the machine is verified or named by the person, the session is idle, there is no hold, the role is not a refused role, AND the caller condition holds: the caller is a person or the lead that launched that child per the audit, or the person lists the id explicitly, a listing that satisfies the caller condition only and overrides no other.

A forgeable (same-user-writable) field can only BLOCK, never UNLOCK.

For S1, the refused roles are `lead` and unknown (absent); it also refuses the caller's own session. `lead` is a person's
`coordinatorRole` only: a coordinator successor an agent launches can read `one-shot`, so S1 must not take a role that is
not `lead` to mean the session is not a coordinator. `one-shot` only fails to be a refused role: every other condition
above still applies.

## Why not the name

Acceptance criterion (#4745): no decision depends on a name. Every end, send, resume or launch decision must be by full
session id or node id and by role and roster state read from the host, never by a name, a label, a folder or a regex over
them; a name is a label for humans only.

## Name strings and fail-open

Further instances of guards that read a session name, or treat absent input as permission, are tracked privately
(slipgates-fleet #1462; #4760 points to the private tracker). S1 and S3 must refuse on absent, null, empty or unreadable
input; treating any of them as permission is a P1. A roster reader cannot see a discovery hold for up to 60 s.

## What S2 does

`lead` is not a new thing to set: the host reads it from the coordinator role that only a person's launch records
(`coordinatorRole`). `one-shot` is the one word a launcher says. Who may record a role is in [v1-launch.md](../protocol/v1-launch.md); how it is published is in
[roster.md](../protocol/roster.md). A row from an unverified machine carries it marked `sessionRoleTrust: "untrusted"`
(none is verified until #1776). The host's own stop and resume paths do not read it. Sessions launched before it stay unknown.
