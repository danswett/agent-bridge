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

Known credentials are masked case-insensitively within adjacent text and across wraps;
argument words/fragments also mask matching words. Wrapped credential/PEM markers remove
key blocks and token-only continuations until ordinary spaced text; orphaned ends mask prior output.
Wrapped URL userinfo is redacted, preserving scheme/host/path, before final line/byte bounds.
This is a console snapshot, not a byte-perfect stream transcript: scrolled-away,
cleared or separately redirected output cannot be recovered.
