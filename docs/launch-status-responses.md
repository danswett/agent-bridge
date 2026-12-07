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
The switch also works alongside `--json <path|->`; it is a CLI option, not a
field sent in the launch request.

The CLI exits 0 for a confirmed launch, 7 for a still-pending record or a lost
answer, 8 for a recorded `waiting-on-person`, and 9 for a recorded failure.
Admission refusals retain their existing exit codes, including watched `busy`
and `refused` records (exit 5). Pending is never permission
to submit again. Malformed watch answers remain pending, with sanitized stderr;
the original launch is not retried. Calls without `--wait` are unchanged.

This is the CLI part of [the native launcher design](design/native-launcher.md).
Publishing waiting-on-person records, durable queue changes and remote watch
continuation remain host-side work; this change adds none of those mechanisms.
