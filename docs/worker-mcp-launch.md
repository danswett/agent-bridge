# Worker MCP list failures

For role-based direct Copilot launches, the host reads server names from the
person's `~/.copilot/mcp-config.json` to apply `launch.workerMcp`. This narrows
cost and context; it is not a security boundary or a new launch authority.
See [host launch](host-launch.md) for the full launch contract.

An existing file must contain a JSON object. If `mcpServers` is present, it
must also be an object. A non-object root or section is an unreadable list,
not an empty list: the launch refuses before starting a process, with
`could not read the MCP server list to narrow it for this role; nothing was started`.
The refusal does not include server names, definitions or file contents.

A missing file, `{}`, an absent `mcpServers` property, and an empty server
object remain valid empty lists. Comments and trailing commas are still
accepted. Server definitions remain opaque; existing per-role name filtering
and built-in MCP handling are unchanged.
