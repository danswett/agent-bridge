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
The existing Linux `halts-upload` policy is unchanged: porting its native validator
also requires a Windows runner and strict mode, never the build fallback.

The standalone `tools/AgentBridge.QualityBootstrap` executable implements the
native download/verification boundary for [5570](https://github.com/danswett/agent-bridge/issues/5570).
It consumes the action's `QUALITY_*`, runner and GitHub environment inputs,
uses `gh api` without copying credentials, and exposes only an allow-listed,
hash-matched, timestamped, pinned-publisher executable with the requested signed
commit version. Refusals report `Quality bootstrap: cause=<name>`; strict mode
fails, while allowed exact-source fallback leaves action outputs unset.
Cleanup errors remain fatal (`cause=io`), never silent best-effort deletion.
This is a preparatory slice: the action still uses `download.ps1`. Trusted
bootstrap distribution and the non-PowerShell action cutover follow separately;
they must not introduce a tool-download cycle or an SDK/build requirement for
strict no-build callers. The execution-map design is unchanged.
