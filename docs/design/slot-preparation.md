# Immutable slot preparation

The payload-only carry of https://github.com/danswett/agent-bridge/pull/2921
uses the shared `SlotPayloadRules` path and dependency-graph rules. It validates
the full Windows runtime closure and release identity without creating a slot,
changing activation or touching legacy `current`.
Payload file paths are unique case-insensitively; no payload file may also be an
ancestor directory of another payload file.

Archives permit at most 10,000 entries, 512 MiB per entry and 1 GiB expanded total.
Archive paths have at most 32 separators. Release slot keys are lowercase, including prerelease identifiers with internal hyphens; receipts retain the requested version. On Windows, preparation rejects untrusted owners or write/delete/permission grants on slot contents and replace-capable ancestry, without repairing existing ACLs.
Release and dependency manifests are bounded at 4 MiB; XML DTDs and duplicate JSON
properties are refused. Streamed bytes must match declared lengths.
The helper can retain its three sidecars or be a sidecar-free closed bundle; the
latter must pass the shared `HostwBundle` verifier for the app/host runtime target.
Neither form is execution proof or a compatibility-marker/activation gate.
Required sidecar executables must have native PE headers matching the selected Windows architecture.
`Prepare` verifies custody, privately extracts canonical required paths and publishes without activation; reuse never repairs bytes or names.
The install root must already exist and pass custody checks before creating `slots`.
Windows staging is created atomically with a protected current-user-only DACL, then checked without narrowing inherited permissions after creation.
Staging is exclusively claimed before cleanup is enabled; cleanup I/O/access failures are diagnostic-only. Reuse requires every packaged path and dependency spelling to resolve. Feed SHA-1/SHA-256 receipts retain their algorithm but share a SHA-256 slot key. Runtime configs (4 MiB maximum) require typed options (including Boolean `applyPatches` and Int32 `rollForwardOnNoCandidateFx`), unique framework names and nonconflicting roll-forward policies; development configs and bundled/sidecar mixing are refused. Actual ZIP32/ZIP64 directory metadata is bounded at 4 MiB before materialization; footer totals are untrusted and Velopack link markers are rejected. Atomic activation remains a separate slice of
https://github.com/danswett/agent-bridge/issues/2869.
