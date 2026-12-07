# Real-console messaging gate: harness

The harness for the real-console messaging acceptance gate (#6094; this part #6095). It starts
real Copilot, Claude and Codex sessions, each in its own new console, types into them with the
host's injector worker, and reads the result back from their screens with the host's own
input-box readers. It never assumes what a console did.

## Where it may run

Only on a disposable test VM: an Azure VM under the owner's Azure account with a cost control, or
a Hyper-V guest on a fleet VM. Never on an owner machine or a fleet VM itself. SRE makes the VM
and writes its marker, `%ProgramData%\AgentBridge\console-gate\disposable-vm.json`:

```json
{ "disposable": true, "kind": "azure-vm", "machine": "<computer name>", "machineId": "<MachineGuid>", "budget": "<Azure budget name>" }
```

A Hyper-V guest has `"kind": "hyperv-guest"` and `"parent": "<fleet VM name>"` instead of `budget`.
`machineId` is `HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid`. Before any console starts, the
harness refuses with a named cause: `no-marker`; `marker-unreadable` (not JSON, not disposable, or
another kind); `marker-other-machine` (another computer name or MachineGuid: copied, or cloned);
`fleet-machine` (`FLEET_TOOLS` is set); `not-virtual` (the firmware is not a VM's);
`no-cost-control` (an Azure marker with no budget); `not-a-guest` (a guest's `parent` is not the
Hyper-V host it reports, or is itself).

## What scenarios get

`ConsoleGateHarness.StartAsync` gives a `GateSession` once the agent's input box is on screen and
empty. It offers `SendAsync` (Enter by default), `SubmittedAsync` (the words left the input box
and the agent drew them above it) and `InputBoxEmptyAsync`; each check returns the rows it judged.
`Stop` ends only the console the harness started.

## Self-test

On the marked VM, with each CLI signed in and the work folder already trusted by each:

```
dotnet run --project tools/AgentBridge.Rehearsal -c Release -- console-gate self-test --injector <host folder>\agent-bridge-injector.exe --work C:\gate-work
```

It sends each agent one short line (one model turn each) and passes only when every agent
submitted it and left an empty input box. Exit codes: 0 pass, 1 fail (a refusal too), 2 not checked.
