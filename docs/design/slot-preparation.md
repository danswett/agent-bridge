# Immutable slot preparation

The payload-only carry of https://github.com/danswett/agent-bridge/pull/2921
uses the shared `SlotPayloadRules` path and dependency-graph rules. It validates
the full Windows runtime closure and release identity without creating a slot,
changing activation or touching legacy `current`.
Payload file paths are unique case-insensitively; no payload file may also be an
ancestor directory of another payload file.

Archives permit at most 10,000 entries, 512 MiB per entry and 1 GiB expanded total.
Release and dependency manifests are bounded at 4 MiB; XML DTDs and duplicate JSON
properties are refused. Streamed bytes must match declared lengths.
The helper can retain its three sidecars or be a sidecar-free closed bundle; the
latter must pass the shared `HostwBundle` verifier for the app/host runtime target.
Neither form is execution proof or a compatibility-marker/activation gate.

Preparation validates a private payload before publishing its immutable directory.
Concurrent callers validate the winning slot and return the same receipt; none
activates it, overwrites it, or touches the pointer or legacy current directory.
Device names and short-name aliases are rejected. Reuse rejects unexpected files
and directories, including empty ones.

Known limit: reparse checks are point-in-time checks, not directory-handle pinning
across validation/publication. Callers must exclude concurrent untrusted filesystem
mutators from the installation ancestry; preparation does not prove atomic path resolution.
Atomic activation remains a separate slice of
https://github.com/danswett/agent-bridge/issues/2869.
