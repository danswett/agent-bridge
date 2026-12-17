# Slipgates MCP server

Gives an agent session the old agent-ha-bridge tool names (`list_agent_sessions`,
`read_agent_session`, `reply_to_agent_session`, `launch_agent_session`, `read_launch_result`,
`get_launch_options`, `end_agent_session`) over the Slipgates host's local pipe, on this machine. Protocol and
environment: [local-pipe.md](../docs/protocol/local-pipe.md#the-mcp-server-mcp).

```
cd mcp && npm ci && npm test
node src/server.mjs        # stdio; started by the agent as a child of its session
```

- No host: the server lists no tools, so agents fall back. A host that rejects the credential fails the connection; with no credential only the read tools are offered.
- Connected: its instructions tell agents to prefer these tools for messaging other sessions.
- `read_agent_usage` adds a read-only view of this host's last `usage.get` report. It is
  listed and callable only with the exact `usage` capability and an accepted agent
  principal. It preserves allowance fields, sources, reading times and errors; it does
  not turn missing data into zero usage. It takes no arguments: no shared/remote reads,
  subscription, refresh, configuration or write path is exposed.
- Replies and launches are refused by the host until agent scopes allow them (AP4/AP5); the
  server reports that as `outcome: "refused"`.
- The legacy Node MCP launches with an omitted role send `default`: direct Copilot workers keep no MCP
  servers unless `launch.workerMcp.default` lists them, except the `slipgates` messaging server, which every worker keeps. Coordinators that relied on full MCP
  must request an explicit role listed in `launch.workerMcp`. Explicit roles are unchanged;
  null, empty and whitespace-only roles are rejected before the pipe call. Person-started
  launches are unchanged. This is a cost/context control, not a security boundary; Claude
  and Codex workers are still not narrowed, and Agency still uses its profile. Caller-supplied
  origin fields are ignored and never forwarded; this does not grant launch authority.
- The .NET `launch_agent_session` instead uses the native Phase 1 grantless envelope.
  Supply `agent` and `workspace` from `get_launch_options`, with optional display `name`.
  It rejects legacy `role`/`resume` arguments. Account, identity, trust and kill-switch
  checks remain; no HA fallback or retries. Results contain `request` (MCP lookup key),
  `launch_request` (native UUID for `wait_for_launch`), native `started`/`refused`/`unconfirmed`,
  `registered`, and any reason/session. Unconfirmed may have started: never retry with a new key.
- `end_agent_session {session_id, request?}` is a thin wrapper over the host's `fleet.end` with the
  all-zero grant id (host-launch.md, #2741). Contract, for any port of this server: `session_id` is the
  full UUID (shortened ids are refused locally); `request` is an optional UUID, fresh by default; the call
  sends `{version:1, request, grant:"00000000-0000-0000-0000-000000000000", session}` and returns
  `{id, request, outcome, reason?}` with outcome `ended`, `refused` or `unknown` (`unconfirmed` from the
  host also means: send the same `request` again, never a new one). Offered with the `sessions.launch`
  capability and an accepted agent principal; every rule (the launch record, own session, unpushed work,
  kill switch) is the host's, never this server's. It never sends `session.stop`.
- The .NET server also offers `convert_to_headless {session_id, machine?}`, a wrapper over the host's
  `session.to-headless` ([v1-sessions.md](../docs/protocol/v1-sessions.md#sessionto-headless)):
  any of the person's sessions but the caller's own, on this machine or another present one
  (`machine`, an exact device id), audited by the host that converts it.
  Only `converted` claims success; `unknown` means no answer came back.
- Not in this slice: the read-only HTTP mode, `ask_via_home_assistant`, other machines.

## Contract tests

`test/contract/cases.json` is the language-neutral contract for this server and for the .NET port (docs/design/beta-messaging.md section 5):
each case names the host's capabilities and principal, the fake host's replies by pipe op, the tool calls, and the expected result or local refusal.
Cases exercising `get_launch_options` name both `sessions.launch` (Node) and
`launch.options` (.NET); the fake principal supplies no scope-derived capabilities.
Named `$uuid:<name>` expectations require the same UUID in the tool output and pipe
payload within that step; bindings reset before the next step.
`test/contract.test.mjs` runs the file against any stdio server command (`SLIPGATES_MCP_COMMAND`, a JSON array; default: this Node server) with a fake host on `AGENT_BRIDGE_PIPE`.
The default Node run requires each exact tool list, including its eight-tool full surface.
Custom-command runs use the .NET expectations: `reply_to_agent_session` is absent even
with `sessions.reply`, and every legacy reply call must return an unknown-tool error,
no structured success and zero host operations. The default Node run retains its legacy
reply listings and call expectations until its separate retirement slice.
The JSON's `tools` and `expect` fields state the retired-tool contract directly;
`nodeTools` and `nodeExpect` preserve the legacy Node reply differences. For launch,
`nativeArgs`, `nativeExpect` and host `nativeReplies` describe the .NET envelope/receipt;
the fake host echoes the sent native request UUID into that receipt.
Custom-command runs otherwise require the same shared tools and permit only the .NET
`send_to_agent_session` extension and, with `sessions.launch`, `resume_agent_session` and
`wait_for_launch`, only for an accepted agent principal; missing other
shared tools, other extras and unattributed send access still fail. This does not establish
.NET runtime parity. The fake host accepts `agent.hello` only with the runner's synthetic
contract token, so dropping or changing the forwarded credential fails the contract.
