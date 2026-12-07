# Resumable transcript discovery

The launch resume list and restore-by-ID lookup use `ResumableStore` to read
Copilot, Claude and Codex session stores. JSONL event tags do not require compact
JSON: spaces and tabs around a property separator preserve the session title
and recorded working folder. The cheap tag prefilter only selects lines to
parse; the parsed event fields determine their meaning. In particular, a nested
`user.message` tag cannot make a different Copilot event the first user prompt.

Copilot still prefers the workspace title, then its first usable prompt.
Claude keeps custom-title, AI-title, first-prompt precedence. Codex reads
`session_meta` and both supported user-message event formats, with the session
index name preferred over the prompt.

This does not widen launch authority or make unreadable transcripts resumable.
Existing bounded head/tail reads, scan limits, live-session exclusions and
[approved-folder checks](host-launch.md#in-order-for-every-launch) remain.
The [launch protocol](protocol/v1-launch.md) still resumes a session only in
its approved recorded folder.
