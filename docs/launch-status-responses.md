# Invalid launch-status responses

The read-only `agent-bridge-host launches status` and `launches list` commands
report malformed or null response timestamps through their normal unavailable
path: exit 6, empty stdout, and stderr identifying `stage=response` and a reason.
They do not retry or submit a launch. A list is validated in full before any row
is printed, so an invalid later row cannot leave partial success output.

Valid status outcomes and list output are unchanged. See
[the launch-status CLI contract](host-launch.md#host-cli-read-launch-status).

## Fleet launch wait

`fleet launch --wait [<seconds>]` submits once, then attaches to the same request
with one `launch.watch` call, not a client polling loop. The default is 600
seconds; an explicit duration must be a positive whole number of seconds.
Submission and watching share this deadline; the ordinary 15-second submission
timeout does not shorten an explicit wait.
The host still receives that original deadline; the client allows the existing
five-second reply margin afterward for the host to serialize and return its last state.
The switch also works alongside `--json <path|->`; it is a CLI option, not a
field sent in the launch request.

The CLI exits 0 for a confirmed launch, 7 for a still-pending record or a lost
answer, 8 for a recorded `waiting-on-person`, and 9 for a recorded failure.
Only a validated, registered grant receipt confirms success. A watched `launched`
record alone cannot prove process-bound grant registration or its counter commit;
it retains `state=launched` and any session id but returns pending, exit 7,
`registered=false`, `uncertain=true` and `reason=unconfirmed`.
Admission refusals retain their existing exit codes, including watched `busy`
and `refused` records (exit 5). Pending is never permission
to submit again. Malformed watch answers remain pending, with sanitized stderr;
the original launch is not retried. Watch timestamps must include a complete date,
time and timezone; date-only and timezone-less values are invalid.
Calls without `--wait` are unchanged.

This is the CLI part of [the native launcher design](design/native-launcher.md).
Publishing waiting-on-person records, durable queue changes and remote watch
continuation remain host-side work; this change adds none of those mechanisms.

## Status wait

`launches status --request <UUID> --wait [<seconds>]` authenticates with the
caller's own session credential and attaches once to `launch.watch`. It never
submits a launch or polls. The default is 600 seconds, with the same positive
whole-second syntax and five-second reply margin as launch wait.

Exit 8 means waiting on a person, 9 means failed, and 7 means pending or a lost
answer. A retained `launched` record alone does not confirm success: the CLI
reads the current `launches.status` projection once and requires `started`,
current registration, recorded permissions and the same session before exit 0.
An ended session or expired ledger row stays pending; a mismatched response is
unavailable, exit 6 with empty stdout. Missing credentials exit 4; an unknown or
expired principal-scoped request reports the host's refusal as unavailable
without retrying or falling back to another caller's ledger entry.

JSON includes `outcome`, the watched `state`, full `session` when known,
`registered` and `uncertain`. Refusals keep their existing codes.
List and status without `--wait` are unchanged. This implements the remaining
CLI surface of [native launcher C1](design/native-launcher.md#42-native-verbs-callable-from-any-agent-session);
queue, idle-end effects and remote continuation are unchanged.
