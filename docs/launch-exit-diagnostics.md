# Early launch exits

Early exits report the native exit code and redacted console tail in the failed launch
reason and host log: at most 20 lines / 4096 UTF-8 bytes. Unavailable capture is explicit.

The same-user session-console pipe carries the combined stdout/stderr snapshot.
Console handles, terminal detection, quoting, environment, trust answers, termination
and job policy are unchanged. Observation lasts at most 20 seconds after the handshake,
ending sooner on child exit or follower release.
Trust prompts do not extend it; expiry/disconnect ends observation, not the agent.

Internal row markers preserve wrap context and argument-word boundaries through redaction.
Known credentials mask adjacent text and wraps; argument words mask fragments before rows join.
Ambiguous padding continues sensitive-looking rows (even banners) until a blank row, including error words.
Wrapped PEM blocks, orphaned ends and URL userinfo are redacted before final bounds; this snapshot cannot recover scrolled-away, cleared or redirected output.
