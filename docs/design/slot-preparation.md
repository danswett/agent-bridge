# Immutable slot preparation

The payload validation carried from https://github.com/danswett/agent-bridge/pull/2921
uses the shared `SlotPayloadRules` path and dependency-graph rules. It validates
the sidecar runtime closure and release identity without creating a slot,
changing activation or touching legacy `current`.
Payload file paths are unique case-insensitively; no payload file may also be an
ancestor directory of another payload file.

Archives permit at most 10,000 entries, 4 MiB of actual central-directory headers
and variable metadata, 512 MiB per entry and 1 GiB expanded total. The supported
0.1.11345 package uses 588 entries and 51,554 directory bytes; footer sizes are not trusted.
Release, dependency and self-contained runtime manifests are bounded at 4 MiB; framework names/versions and probing paths are validated; XML DTDs and duplicate JSON
properties are refused. Streamed bytes must match declared lengths.
The helper can retain its three sidecars or be a sidecar-free closed bundle; the
latter passes the shared `HostwBundle` verifier on its staged/reused file for the app/host runtime target, not a buffered archive copy.
Embedded bundle markers with sidecars are refused, not treated as an unbundled apphost.
Neither form is execution proof or a compatibility-marker/activation gate.
`Prepare` verifies package custody, privately extracts canonical required paths and
atomically publishes a slot. Reuse verifies bytes and every required spelling without repair; directory checks use sorted prefix lookups.
Neither writes the active pointer or legacy `current`; activation remains a separate slice of
https://github.com/danswett/agent-bridge/issues/2869.
