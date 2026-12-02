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
