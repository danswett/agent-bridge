# Real-console messaging gate: harness

The harness for the real-console messaging acceptance gate (#6094; this part #6095). It starts
real Copilot, Claude and Codex sessions, each in its own new console, types into them with the
host's injector worker, and reads the result back from their screens with the host's own
input-box readers. It never assumes what a console did.

## Where it may run

Only on a disposable test VM: an Azure VM under the owner's Azure account with auto-shutdown,
TTL cleanup and a budget, or
a Hyper-V guest on a fleet VM. Never on an owner machine or a fleet VM itself. SRE makes the VM
and writes its marker, `%ProgramData%\AgentBridge\console-gate\disposable-vm.json`:

```json
{ "disposable": true, "kind": "azure-vm", "machine": "<computer name>", "machineId": "<MachineGuid>", "budget": "<Azure budget name>", "resourceId": "<Azure VM resource ID>", "expiresAt": "<ISO-8601 expiry with offset>" }
```

A Hyper-V guest has `"kind": "hyperv-guest"` and `"parent": "<fleet VM name>"` instead of `budget`
and `resourceId`; it also needs `expiresAt`.
`machineId` is `HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid`. Before any console starts, the
harness refuses with a named cause: `no-marker`; `marker-unreadable` (not JSON, not disposable, or
another kind); `marker-other-machine` (another computer name or MachineGuid: copied, or cloned);
`fleet-machine` (`FLEET_TOOLS` is set); `not-virtual` (the firmware is not a VM's);
`marker-expired` (missing or elapsed expiry); `no-cost-control` (an Azure marker with no budget);
`azure-unverified` (the marker's resource ID does not match Azure instance metadata, or metadata
is unavailable); `not-a-guest` (a guest's `parent` is not the
Hyper-V host it reports, or is itself).

The Azure check reads only the local IMDS resource ID, without credentials or a proxy, with a
two-second timeout and no redirects. SRE must verify that resource's subscription is the owner's,
the named budget exists, auto-shutdown and TTL deletion are configured, and the marker expires
no later than the cleanup deadline. The gate verifies identity and attestation expiry; it does
**not** query Azure billing or shutdown policy, create a budget, or delete the VM. A budget is
an alert, not a spending cap. The SRE marker is an attestation, not proof of those Azure policies.
Do not renew it without rechecking the real policies. Hyper-V parent fleet membership is also
SRE-attested; the guest independently checks its reported host name.

## What scenarios get

`ConsoleGateHarness.StartAsync` gives a `GateSession` once the agent's input box is on screen and
empty. It offers `SendAsync` (Enter by default), `SubmittedAsync` (the entire nonempty expected
text is visible above an explicitly empty box) and `InputBoxEmptyAsync`. Submission requires a
matching successful `SendAsync` and a new user-message block beyond the preserved pre-send screen
prefix. It compares all normalized non-whitespace characters within that block, including indented
wrapped rows; assistant entries cannot supply a missing ending, and an old identical echo fails.
Entry-like glyphs at a continuation's start also refuse; these layout assumptions still need real-VM qualification.
A collapsed payload, lost prefix, scroll or ambiguous layout fails closed. Emptiness follows each host reader's
own verdict, including Codex's footer, not trimmed content. Each check returns only a fixed
diagnostic and row count, never screen rows, box text, or provider error messages.
`SendAsync` rereads the certified empty composer before pasting, then rereads the complete pasted
text before a separate submit, allowing complete visible Claude/Codex pastes up to the viewport, including Codex's status-only footer.
Each worker write pins the composer; Copilot footer/mode checks allow spinner animation, while changed drafts,
dialogs and modes refuse without further keys. Control characters become spaces, as in host replies.
A complete paste may wrap and contain dialog-like words; Codex's status-only/dialog-word combination remains unqualified and may refuse.
Dialogs outside the paste and incomplete pastes still refuse without submitting or clearing it.
The injector folder must contain the matching `agent-bridge-host.exe` with its session-long,
kill-on-close job bootstrap. Reads target that bootstrap, not its short-lived launcher.
`Stop` ends only that retained bootstrap; its job also ends detached descendants after a handoff.

## Self-test

On the marked VM, with each CLI signed in and the work folder already trusted by each:

```
dotnet run --project tools/AgentBridge.Rehearsal -c Release -- console-gate self-test --injector <host folder>\agent-bridge-injector.exe --work C:\gate-work
```

It sends each agent one short line (one model turn each) and passes only when every agent
submitted it and left an empty input box. Exit codes: 0 pass, 1 fail (a refusal too), 2 not checked.
Ctrl+C stops the current self-test, cleans up its console and returns 2 without starting another CLI.
