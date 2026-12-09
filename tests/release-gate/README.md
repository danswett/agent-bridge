# Release gate v1

Native Node 22+ [v1](https://github.com/danswett/agent-bridge/issues/6438) of the [release gate](https://github.com/danswett/agent-bridge/issues/736).
No dependencies; first-run UI, feedback, promotion and VM provisioning are excluded.

**Only run on a fresh disposable Azure Windows VM, never a live bridge or owner's machine.**
Only source/fake tests may run locally; no spend or release of lab holds is authorized.
Provision Node, .NET 10, WinGet and an interactive console (stdin must be a TTY).
Tag the VM `slipgates-release-gate=disposable` and supply its exact IMDS VM id.
Existing product/agent files, homes, processes, registrations or tasks refuse preflight.
Supply `RELEASE_GATE_COPILOT_TOKEN` for authorized `danswett` **only in process memory**.
Never copy sign-ins, put credentials in arguments/files or answer sign-in/permission/trust prompts.
The person running the gate explicitly authorizes unattended tools, paths and URLs with
`--copilot-permissions allow-all`; this applies only to the disposable run, not stored trust.
Prebuild `tools\AgentBridge.AcceptRelay` from the release's source; supply `accept-relay.dll`.
Read User `AGENT_BRIDGE_NUGET_SOURCE`; when set, build with `--source <value> -p:NuGetAuditSources=<value>`.

```text
node tests\release-gate\gate.mjs --manifest <download-page HTTPS beta-release.json URL> --vm-id <VM id> --relay-dll <absolute accept-relay.dll> --out <new absolute output directory> --copilot-permissions allow-all
```

The manifest binds architecture/version, installer name, size and SHA-256. Only Copilot is
installed using product WinGet options and `hooks install copilot`; its home is pinned.
The interactive session stops only after its prompt reaches the Noise/loopback client and
a real hook spools; missing hook evidence fails within 60 seconds of the observed prompt.
Owned trees receive bounded shutdown before independent uninstaller attempts; unused time
is redistributed. Cancellation/disposal release inherited pipes; unverifiable exited trees fail.
Cleanup checks files, hooks, instructions, profiles, tasks, HKCU toast/COM, Start Menu root
and resolved Desktop. Leftovers fail, never erased to manufacture PASS; Windows history
caches, WinGet dependency runtimes and test-generated transcripts are excluded.
`result.json`/stdout expose only PASS/FAIL, UTC step times/durations and fixed codes. Exit 0 requires all steps PASS within ten minutes **including cleanup**.
Failures still attempt bounded cleanup; invalid arguments/evidence exit 2. Discard the VM.

Offline fake tests: `node --test --test-concurrency=1 tests\release-gate\gate.test.mjs`
