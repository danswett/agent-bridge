# Distinguishing a terminal-wide incident from a host incident

Use already existing evidence when several sessions disappear together. This is
read-only triage for a person, not a crash reproduction or a recovery procedure.
Shared timing alone does not identify which process failed.

## Decide what the evidence supports

Match the incident's time and affected sessions to the faulting executable, not
just to an event number or a missing window.

| Evidence around the incident | Supported conclusion | What it does not prove |
|---|---|---|
| Windows Logs > Application, provider **Application Error**, event ID **1000**, faulting application **WindowsTerminal.exe**, with matching time and sessions lost together; existing evidence that the serving bridge host continued supports the distinction | A Windows Terminal crash consistent with a terminal-wide incident | That every simultaneous loss had that cause, that the bridge host also crashed, or that current isolated launches used Terminal |
| A matching crash event naming **agent-bridge-host.exe**, established to be the serving host rather than the short-lived console bootstrap; or an independently established serving-host stop/restart at that time | A host incident; call it a host crash only when crash evidence supports that | A stop/restart alone does not identify its cause or prove an OS-level crash |
| An event naming **conhost.exe** or one agent, a reboot/logon change, missing logs, unmatched times, or conflicting evidence | Other incident or **UNKNOWN**; retain the executable and uncertainty | A terminal-wide or serving-host crash |

If evidence supports both a Terminal crash and a host interruption, record both;
do not force a single cause. An offline registry row or a gap in `host.log` alone
proves neither. Absence of event 1000 is not proof that no crash occurred.

## Inspect existing evidence

1. Establish the reported incident time, time zone and sessions lost together.
   Record times in Pacific with the date and UTC offset; reconcile any different
   event/log time zone before correlating them.
2. In **Event Viewer > Windows Logs > Application**, inspect the existing events
   around that time. For an **Application Error / 1000** entry, check its faulting
   application, faulting module and timestamp together. Event ID 1000 by itself
   does not distinguish Terminal, the bridge host or another application.
3. Keep only the relevant metadata: event time/offset, provider, event ID,
   faulting executable and version, faulting module, exception code, and PID or
   report/WER identifier when already present and needed to correlate the event.
   Do not copy whole event dumps, command lines or private paths into reports.
4. Compare with existing serving-host continuity evidence immediately before and
   after the incident: relevant timestamps in that profile's `logs\host.log`,
   and host version, process/start identity or `machine.instance` if already
   recorded. `machine.instance` identifies a serving run; a changed instance
   indicates a different run, not why the previous one ended. The host opens
   `logs\host.log` under the selected profile, not a universal default-profile
   path ([source](../../src/AgentBridge.Host/Program.cs)).
5. Record the supported classification, the matched evidence and what remains
   **UNKNOWN**. Preserve available version/time evidence rather than assuming
   the installed host has the implementation currently on main.

Use existing records only. Do not induce a crash, generate console load, enable
verbose logging, start a trace/capture or attach a debugger. Do not read
credentials or configuration contents. Missing evidence stays unknown; this
runbook does not authorize an agent to probe a live incident host.

## The original reported incident

[The original issue](https://github.com/danswett/agent-bridge/issues/5047)
reports that at **2026-12-01 19:21:25 PT**, Windows Terminal
**1.25.2611.9001** faulted in **Microsoft.Terminal.Control.dll** with an access
violation (WER bucket **1213607455313947542**). All agent sessions on the reported
machine died together, while the bridge host reportedly kept running.

That is the report for that incident, not a diagnosis of a later machine failure
or evidence of a regression after
[the isolated-launch change](https://github.com/danswett/agent-bridge/pull/5050).

## What the current launch path means

[Terminal process isolation](../host-launch.md#terminal-process-isolation)
documents the source contract accepted in
[the isolated-launch change](https://github.com/danswett/agent-bridge/pull/5050):
Windows launches, reboot restore and `fleet.resume` use the same dedicated
console path, never Windows Terminal's shared process.
[ConsoleStartup.Command](../../src/AgentBridge.Host.Delivery/Launch/AgentStarter.cs)
uses the system `conhost.exe -ForceNoHandoff` with a short-lived
`agent-bridge-host.exe --session-console` bootstrap.
[SessionConsole](../../src/AgentBridge.Host.Delivery/Launch/SessionConsole.cs)
publishes the client's PID and creation time before the client is resumed.
The bootstrap then exits; that exit alone is not a client/session crash or a
serving-host crash.

This source contract is not proof that a particular installed host adopted it
or that a live terminal-crash canary passed. It does not establish survival of a
host crash or implement the follow-on ConPTY design. Session job/resource-cap
work has its own scope; consult the current launch documentation rather than
inferring job ownership or lifetime from a bootstrap exit.

## Restore labels are not crash diagnoses

[Restoring after a reboot or a crash](../host-launch.md#restoring-after-a-reboot-or-a-crash)
explains that restore's legacy cause `crash` means **unexpected stop**, not a
confirmed OS crash. External stopping or a launcher's job closing can leave the
same record. On the same boot, restoration logic can classify a session as
"died with the host" without establishing which executable faulted.

A reboot or logon change is different evidence and can produce cause `reboot`.
Do not promote a restore label, a host-log gap or an offline registry row into a
Terminal or host crash diagnosis.

## Registered but not ready is not a terminal crash

For a launcher that registers before its window is ready, such as interactive
Copilot, [LaunchService](../../src/AgentBridge.Host.Delivery/Launch/LaunchService.cs)
has a default `ReadyWait` of **20 seconds** after registration. Its
registered-but-unready branch logs "registered as session ..., but its window
was not seen ready within 20 s" and returns `Unconfirmed` (`unconfirmed` on the
wire). The session appeared; readiness, including whether a startup question
is waiting, is not known. This is neither proof of a terminal crash nor proof
that nothing launched, and it does not authorize a relaunch.

Do not answer a startup/trust/permission question or drive a hidden console to
resolve that uncertainty. [Show window](../host-launch.md#showing-a-session-window)
is for the local app or a remote device with a current person pin, not agents,
scripts or host/service peers. A generic COMException or a resource hypothesis
without matching crash evidence remains **UNKNOWN**. Do not change
`launch.hiddenConsole`, desktop heap, host configuration, ACLs or trust; kill
`conhost`; or restart the host as part of this triage. Hand the minimal evidence
and unresolved question to the responsible lead/person instead.
