# Invalid launch-status responses

The read-only `agent-bridge-host launches status` and `launches list` commands
report malformed or null response timestamps through their normal unavailable
path: exit 6, empty stdout, and stderr identifying `stage=response` and a reason.
They do not retry or submit a launch. A list is validated in full before any row
is printed, so an invalid later row cannot leave partial success output.

Valid status outcomes and list output are unchanged. See
[the launch-status CLI contract](host-launch.md#host-cli-read-launch-status).
