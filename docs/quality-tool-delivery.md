# Signed Quality tool delivery

[Delivery scope](https://github.com/danswett/agent-bridge/issues/4983).
Every main push publishes `quality-win-x64-<full commit SHA>` for 90 days when
`APP_SIGNING` is enabled. Build and signing are separate jobs; signing uses the
app's existing `signing` environment, Azure OIDC identity, account, profile and
publisher EKU. The official Artifact Signing action signs the single-file tool
directly rather than using the app's Velopack installer wrapper. No new secrets.
The bundle uses the runner's preinstalled .NET 10 shared frameworks, not a bundled
runtime, so metadata scanning can resolve framework DLLs. No SDK is needed to run it.
The build job smoke-tests `shard-verify` against a framework-dependent test assembly.

On Windows X64, replace tool provisioning with
`- uses: ./.github/actions/quality-tool`, then run `agent-bridge-quality <command>`.
Grant `contents: read` and `actions: read`. The action checks delivery-workflow
provenance, SHA256, timestamped Authenticode publisher and the signed commit version
before adding the executable to PATH. Missing, expired or invalid delivery builds
the exact requested source commit with .NET 10 instead; PR merge commits use this too.
Set `allow-build: 'false'` to fail closed without checkout, SDK install or build.
For checkout-free jobs use the remote action pinned to a reviewed full commit SHA.
The Linux `halts-upload` caller uses the interim native-port build allowance:
it resolves current main, checks out that exact source and builds Quality using
the product dependency cache before validating that commit's policy. It does not
consume the Windows signed-tool action or change that action's strict-mode contract.

The standalone `tools/AgentBridge.QualityBootstrap` executable implements the
native download/verification boundary for [5570](https://github.com/danswett/agent-bridge/issues/5570).
It consumes the action's `QUALITY_*`, runner and GitHub environment inputs,
uses `gh api` without copying credentials, and exposes only an allow-listed,
hash-matched, timestamped, pinned-publisher executable with the requested signed
commit version. Refusals report `Quality bootstrap: cause=<name>`; strict mode
fails, while allowed exact-source fallback leaves action outputs unset.
Cleanup errors remain fatal (`cause=io`), never silent best-effort deletion.
The delivery workflow also publishes `quality-bootstrap-win-x64-<full commit SHA>`
for 90 days. Its framework-dependent single-file `agent-bridge-quality-bootstrap.exe`
is built without signing authority, then signed and verified in the existing signing
job. `bootstrap-pin.json` in that artifact and the successful upload's job summary
record the signed executable's SHA-256 and source commit; the summary also links
the published archive and its separate archive digest. Neither is an automatic
repository-pin update.

The CODEOWNERS-protected `.github/actions/quality-tool/bootstrap-pin.json` is the
reviewed trust anchor for that executable, with `bootstrap-pin.schema.json`
defining its format. **Pin value pending publish:** both values remain null until
a real successful publication supplies them. A reviewed PR must copy the tuple
from that published artifact/workflow evidence, never from a builder's local
binary, a PR build or the archive digest. The staged native pin reader refuses
missing/null pins with `cause=pin-missing`, malformed/ambiguous pins with
`cause=pin-malformed`, and read failures with `cause=io`.

The action still uses `download.ps1`; no caller consumes the new pin yet. The next
slice verifies bootstrap downloads against the populated pin before execution,
without an SDK/build requirement for strict no-build callers. Attestation is
[follow-up 5996](https://github.com/danswett/agent-bridge/issues/5996), not this
trust anchor. The execution-map design is unchanged.
