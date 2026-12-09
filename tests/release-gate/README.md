# Release gate v1

Implements [the bounded v1 slice](https://github.com/danswett/agent-bridge/issues/6438)
of [the release gate](https://github.com/danswett/agent-bridge/issues/736).
First-run UI, feedback and promotion are not part of this gate. This is native
Node 22+ code, not a PowerShell wrapper; it needs no npm install or build.

**Run the gate only on a fresh disposable Azure Windows VM, never on a live
bridge machine or the owner's machines.** Source and fake unit tests may be
checked locally. A workflow/provisioner is a separate slice; this tool creates
no VM, authorizes no spend and clears no existing lab execution hold.

Before an authorized run, provision Node, .NET 10, WinGet and an interactive
Windows desktop. Tag the VM `slipgates-release-gate=disposable`; supply its exact
IMDS VM id. Existing product/agent homes, legacy bridge, product processes,
CLI, product registry registrations or tasks refuse the run before installation.
Use a dedicated per-run lab Copilot token for the authorized `danswett` account, supplied **only in process memory**
as `RELEASE_GATE_COPILOT_TOKEN`; never copy a stored sign-in or put credentials
in arguments/files. No sign-in, permission or trust prompt is answered.

Prebuild the existing `tools\AgentBridge.AcceptRelay` helper from the selected
release's source on the disposable VM. Before any .NET build, read the User
`AGENT_BRIDGE_NUGET_SOURCE`; when set, use `--source <value>` and
`-p:NuGetAuditSources=<value>`. Supply the resulting `accept-relay.dll`.
This reuses the existing loopback-only product relay plus fake GitHub and the
existing PWA Noise/channel/HostClient stack; no fixture host or invented session
stands in for the installed host or real Copilot CLI.

From a person-started terminal on that VM:

```text
node tests\release-gate\gate.mjs --manifest <download-page HTTPS beta-release.json URL> --vm-id <VM id> --relay-dll <absolute accept-relay.dll> --out <new absolute output directory>
```

The page's manifest selects the architecture/version; verified size and SHA-256
bind the downloaded installer. The run installs it, installs **only Copilot**
with the product's existing WinGet package/options, registers its hooks with
`hooks install copilot`, explicitly restarts into a loopback test relay, then
starts a real noninteractive Copilot session. A unique prompt must arrive at the
test client through Noise and the relay, and the real session must spool a hook.
It then runs the product and CLI uninstallers and checks files, hook ownership,
instructions, profile files, tasks, owned HKCU registry registrations (including
toast/COM activation) and shortcuts. Windows execution-history caches are not
product-owned registry registrations.
Retained product data is a **failure**, not deleted to manufacture a pass.
WinGet's dependency runtimes and test-generated agent transcripts are not
product installation artifacts and are not removed.

`result.json` and stdout contain one PASS/FAIL result, each step's UTC start time
and elapsed milliseconds, total elapsed time and fixed failure codes, never
raw child output, account data or transcripts. Exit 0 requires every step PASS
and at most ten minutes, **including cleanup**. Failed/partial installs and
timeouts still attempt bounded cleanup; timeout is never green. Invalid
arguments/evidence failures exit 2. Always discard the VM after the run,
especially after a timeout or interrupted child installer.

Offline verification (no installs, host starts, agent sessions or network):

```text
node --test --test-concurrency=1 tests\release-gate\gate.test.mjs
```
