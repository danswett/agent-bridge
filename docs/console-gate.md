# Real-console messaging gate: harness

The harness for https://github.com/danswett/agent-bridge/issues/6095 starts real Copilot, Claude
and Codex in separate consoles, types with the host's injector, and reads with its input-box readers.

## Where it may run

Only on an SRE-provisioned disposable Azure VM in the owner's account with auto-shutdown, TTL
cleanup and a budget, or a Hyper-V guest on a fleet VM. Never on an owner machine or fleet VM itself.
SRE writes `%ProgramData%\AgentBridge\console-gate\disposable-vm.json`:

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

The Azure check reads only local IMDS identity (two-second timeout, no credentials, proxy or redirects).
SRE verifies subscription ownership, the budget, shutdown and TTL deletion, then issues a marker
expiring by cleanup. Admission checks identity and expiry, not those policies or provisioning.
Budgets alert, not cap spending. Recheck policies before renewing. Hyper-V parent fleet membership
is SRE-attested; the guest independently checks its reported host name.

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
`SendAsync` rereads the certified empty composer, uses the host's surrogate-safe 100-unit/40-ms
Claude chunks with per-chunk screen checks, and verifies the entire paste before a separate submit.
Each worker write pins the composer; Copilot footer/mode checks allow spinner animation, while changed drafts,
dialogs, modes and pending shell prefixes refuse without further keys. Control characters become spaces, as in host replies.
A complete paste may wrap and contain dialog-like words, including with Codex's status-only footer.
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
