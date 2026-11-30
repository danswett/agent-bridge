# Session role in the fleet roster (#4745)

Status: slice S2, the `sessionRole` field, is what is built. S1 (the fleet end tool that reads it) and S3 (sending it at
launch) are not: the end conditions below are their design, and nothing in this repository enforces them yet.

## The invariant

A role may only ever refuse, never allow: a same-user-writable field must be able to block and never to unlock. An end is allowed only when the id matches the roster row, the machine is verified or named by the person, the session is idle, there is no hold, the role is not a refused role, AND the caller is a person or the lead that launched that child per the audit, or the person lists the id explicitly.

A forgeable (same-user-writable) field can only BLOCK, never UNLOCK.

For S1, the refused roles are `lead` (a coordinator, lead, Chief or SRE session) and unknown (absent); it also refuses the
caller's own session. `one-shot` only fails to be a refused role: every other condition above still applies.

## Why not the name

SRE observed (Nov 29, 2026 PT) one session listed under its worktree folder's name and later under the plain parent folder's:
session names follow the working folder and change. So "a name is not merely self-set and forgeable, it is not even STABLE
over the life of a session: identity evidence that mutates cannot gate a destructive action." That is the argument for
resolving a session id against the roster, and for a role recorded by the host rather than claimed by the session. A folder
label that carries an id is still evidence, but a label alone is not proof.

## Name strings and fail-open

Further instances of guards that read a session name, or treat absent input as permission, are tracked privately
(slipgates-fleet #1462; #4760 points to the private tracker). S1 and S3 must refuse on absent, null, empty or unreadable
input; treating any of them as permission is a P1.

## What S2 does

`lead` is not a new thing to set: the host reads it from the coordinator role that only a person's launch records
(`coordinatorRole`). `one-shot` is the one word a launcher says. Who may record a role is in [v1-launch.md](../protocol/v1-launch.md); how it is published is in
[roster.md](../protocol/roster.md). A row from an unverified machine carries it marked `sessionRoleTrust: "untrusted"`
(none is verified until #1776). The host's own stop and resume paths do not read it. Sessions launched before it stay unknown.
