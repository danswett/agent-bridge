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

Publication/reuse carries https://github.com/danswett/agent-bridge/pull/3214.
`Prepare` retains the checksum-verified package, validates before writes, extracts
into a unique private stage under `root\slots`, verifies every file, then renames
the directory without overwrite. Existing or competing winning slots are checked
against the package, never repaired. Case-insensitive matches must be distinct;
a duplicate cannot substitute for a missing dependency. Only owned stages are removed.
Canonical path/reparse checks reuse `CoordinatorHandoff.Full`; ancestry is checked,
not retained across every operation, so the existing same-user ancestor rename race
and power-loss directory durability limitation remain. A receipt is not a live lease.
Neither legacy `current` nor an activation pointer is touched. Activation remains
a separate slice of https://github.com/danswett/agent-bridge/issues/2869.
