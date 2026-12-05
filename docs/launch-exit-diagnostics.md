# Early launch exits

When a launched process exits before its session registers, the failed launch
reason and host log include the native exit code and a redacted console tail,
at most 20 lines / 4096 UTF-8 bytes. Unavailable capture is explicit.

The existing same-user session-console pipe carries the combined console
stdout/stderr snapshot. Handles remain real console handles: no stdout/stderr
redirection, changed terminal detection, argument quoting, environment, trust
answer, process termination or job-policy change. The bootstrap observes for at
most 20 seconds after its start handshake, ending sooner on child exit or follower release.
Trust prompts do not extend it; expiry/disconnect ends observation, not the agent.

Argument words and known credential values (including wrapped fragments) mask
matching output words conservatively; complete known values across row wraps, credential-shaped
lines and their token-only continuation rows (until ordinary spaced text), and private-key blocks are removed
too, including wrapped PEM delimiters. The snapshot retains preceding buffer rows for redaction; orphaned key ends
also redact their preceding output. URL userinfo, including console-row wraps, is replaced
with `[redacted]` regardless of the environment variable name, preserving the
scheme, host and path. Sanitization precedes the final line/byte bounds.
This is a console snapshot, not a byte-perfect stream transcript: scrolled-away,
cleared or separately redirected output cannot be recovered.
