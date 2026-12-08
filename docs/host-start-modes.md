# Windows host start modes

The host needs a signed-in Windows desktop to reach agent consoles. Neither mode
runs it as a Windows service or makes it work before Windows signs someone in.
The difference is **who signs in after a restart**.

## Start when you sign in

In Settings, turn on **Start the host when I sign in to Windows**. The installed
app enables this on its first setup; turning it off later sticks.
Windows starts the host only after that user signs in. This is the mode for
laptops and for machines where automatic sign-in is not appropriate.

A per-user, per-profile scheduled task runs the host unelevated in that user's
interactive session. Its windowless launcher starts the host without a console
window and watches it for crashes. The Slipgates app's startup setting is
separate; a visible app window is not required for the host to run.
See [the logon task details](app-windows.md#starting-the-host-at-logon-a-scheduled-task).

## Start a VM unattended after a restart

This is opt-in for a VM with a dedicated **standard, non-administrator account**,
not a laptop. Windows signs that account in automatically, then its existing
logon task starts the same host. It is automatic sign-in, not a boot-time service.

First sign in as the dedicated account, install/set up Slipgates for it and
enable its host-at-sign-in setting. Then a person at the machine runs this in an
elevated terminal, using that account's actual name:

```powershell
agent-bridge-host setup-unattended --user DOMAIN\hostuser
```

For a local account, use its name without `DOMAIN\`. The command asks for the
password with masked input; never put the password in an argument. It stores the
password as Windows' LSA `DefaultPassword` secret, removes a plaintext Winlogon
password value, grants interactive logon and denies network and Remote Desktop
logon for that account. The CLI configures Windows sign-in; **it does not create
the host's scheduled task**.

**Security risk:** automatic sign-in leaves an unlocked desktop at the console.
Anyone who can reach that console can use the account, and an administrator can
read its LSA secret. This is not a way to hide the password from administrators.
Do not enable it on a laptop or a machine whose console is not protected.

The app core has an unattended-start interface, but the current Windows app
does not wire it to Settings. Use the person-run CLI above, not an assumed UI
toggle. That CLI checks elevation, administrator membership, Windows Hello-only
sign-in and legal-notice policy; it does not check whether the machine is a laptop.
Its Windows settings are machine-local: this path does not save mode or revoke
state off the machine, so a replacement VM needs setup again.

## Windows, updates and troubleshooting

Both modes use the same hidden host launcher, app/host package and update
controls. Automatic sign-in does not itself install an update. When the app
handles an update, a window already open can show progress; an update started
while its window is closed does not open one.
See [updates](app-windows.md#updates-velopack-one-version-for-app-and-host).

If the host does not return, check that the intended account signed in and that
its host-at-sign-in task is enabled. Opening the app and pressing **Start** is
separate from enabling automatic startup. For launcher failures, use the host
log shown by the app; [host configuration](host-config.md) explains its location.

If unattended setup refuses, follow the reported reason: an administrator
account, a non-elevated terminal, Hello-only sign-in or a legal notice can block
it. Do not bypass organizational sign-in policy. Host-management commands are
refused inside an agent session (exit 4); a person must run them at the machine.
After an incomplete setup, revoke it rather than assuming nothing changed.

## Undo unattended start

A person runs this in an elevated terminal:

```powershell
agent-bridge-host disable-unattended
```

It switches automatic sign-in off, deletes the LSA password secret and Winlogon
auto-logon values, and removes the logon rights this tool set for the recorded
account. If no account is recorded, repeat with `--user DOMAIN\hostuser` to remove
those rights. An incomplete revoke reports failure; rerunning finishes removal.
It does not restore a snapshot of earlier account-rights policy.

Revocation does not stop a desktop already signed in or remove the host's logon
task. The next restart waits for normal sign-in. To also stop future host-at-sign-in
starts, turn off **Start the host when I sign in to Windows** in that account's
Settings; use **Stop** separately for the running host.

## Source and scope

This guide documents existing code, not an activation or runtime test:
[scheduled task and mode seam](../src/AgentBridge.App.Core/HostManager.cs),
[app wiring](../src/AgentBridge.App/App.xaml.cs),
[setup and revoke](../src/AgentBridge.Host/UnattendedCommands.cs),
[Windows secret and policy adapter](../src/AgentBridge.Host/WindowsUnattendedSystem.cs).
Part of [the start-mode documentation issue](https://github.com/danswett/agent-bridge/issues/1626)
under [daily-use reliability](https://github.com/danswett/agent-bridge/issues/750).
