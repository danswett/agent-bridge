# Early launch exits

Early exits report the native exit code and redacted console tail in the failed launch reason and host log: at most 20 lines / 4096 UTF-8 bytes. Unavailable capture is explicit.
The same-user session-console pipe carries the combined stdout/stderr snapshot. Console handles, terminal
detection, quoting, environment, trust answers, termination and job policy are unchanged.
Observation lasts at most 20 seconds after the handshake, ending sooner on child exit or follower release.
Trust prompts do not extend it; expiry/disconnect ends observation, not the agent.
Internal row markers preserve wrap context and argument-word boundaries. Known credentials (including pwd)
and argument words of at least three characters mask embedded values across wraps; fragment masking remains.
Ambiguous wrap padding is dropped; credential rows are detected before argument masking and own continuations until a blank row.
Wrapped PEM blocks, orphaned ends and URL userinfo are redacted before bounds; scrolled-away, cleared or redirected output cannot be recovered.
