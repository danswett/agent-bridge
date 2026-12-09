# Release gate v1

Native Node 22+ [v1](https://github.com/danswett/agent-bridge/issues/6438) of the
[release gate](https://github.com/danswett/agent-bridge/issues/736).
No dependencies; first-run UI, feedback, promotion and VM provisioning are excluded.

**Only run on a fresh disposable Azure Windows VM, never a live bridge or owner's machine.**
Only source/fake tests may run locally. This tool authorizes no spend or release of lab holds.

Provision Node, .NET 10, WinGet and an interactive desktop/console (stdin must be a TTY); tag the VM
`slipgates-release-gate=disposable` and supply its exact IMDS VM id.
Existing product/agent files, homes, processes, registrations or tasks refuse preflight.
Supply a per-run lab Copilot token for authorized `danswett` **only in process memory**
as `RELEASE_GATE_COPILOT_TOKEN`. Never copy sign-ins or put credentials in arguments/files;
answer no sign-in, permission or trust prompts.

Prebuild `tools\AgentBridge.AcceptRelay` from the release's source; supply its `accept-relay.dll`.
Read User `AGENT_BRIDGE_NUGET_SOURCE` before builds; when set, pass
`--source <value> -p:NuGetAuditSources=<value>`. The helper reuses the product relay/PWA client stack.

```text
node tests\release-gate\gate.mjs --manifest <download-page HTTPS beta-release.json URL> --vm-id <VM id> --relay-dll <absolute accept-relay.dll> --out <new absolute output directory>
```

The page manifest binds architecture/version, installer name, size and SHA-256.
Only Copilot is installed using product WinGet options and `hooks install copilot`;
its home is pinned to the checked hook directory. Its interactive session stays alive
until a real prompt reaches the Noise/loopback client, then stops; a real hook must spool.
Owned trees stop before uninstall;
cancellation/disposal release inherited pipes by deadline. Unverifiable exited trees fail.
Uninstallers get independent deadlines; a stalled product removal cannot skip CLI removal.
Cleanup checks files, hooks, instructions, profiles, tasks, HKCU toast/COM, the Start Menu root
and the resolved (possibly redirected) Desktop.
Leftovers fail, never erased to manufacture PASS. Excludes Windows history caches,
WinGet dependency runtimes and test-generated transcripts.

`result.json`/stdout report PASS/FAIL, per-step UTC starts/durations and fixed failure codes,
never raw output/account data. Exit 0 requires every step PASS within ten minutes
**including cleanup**; failures still attempt bounded cleanup. Invalid arguments/evidence
exit 2. Always discard the VM after the run.

Offline fake tests: `node --test --test-concurrency=1 tests\release-gate\gate.test.mjs`
