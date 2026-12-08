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
`Prepare` verifies custody, privately extracts canonical required paths and publishes without activation; reuse never repairs bytes or names.
Staging permission failures clean up only this attempt. Runtime configs (4 MiB maximum) require unique ordinal framework names and valid case-insensitive roll-forward policies; bundled/sidecar mixing is refused.
Actual ZIP32/ZIP64 directory metadata is bounded at 4 MiB before materialization; footer totals are untrusted and Velopack link markers are rejected. Atomic activation remains a separate slice of
https://github.com/danswett/agent-bridge/issues/2869.
