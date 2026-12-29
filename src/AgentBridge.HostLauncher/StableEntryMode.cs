using System.Diagnostics;
using AgentBridge.App.Core;
using AgentBridge.Host.Core.Processes;

namespace AgentBridge.HostLauncher;

public static class StableEntryMode
{
    internal static async Task<int?> RunGuardedAsync(string? image, string[] args, Action<string> log,
        Func<ProcessStartInfo, Task<int>>? run = null, bool resumed = false, Action<string>? tell = null, Func<IDisposable?>? hold = null)
    {
        try
        {
            return await RunAsync(image ?? throw new InvalidOperationException("Missing launcher image path."),
                args, run, resumed, log, hold).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        {
            log($"stable-entry failed: {e.GetType().Name}: {e.Message}");
            // The root launchers have no window, so a person opening the app saw nothing at all (#8385): the app's
            // launcher says why and what to do. The host's, run by the sign-in task with nobody there, only logs.
            if (Path.GetFileName(image) == "AgentBridge.exe")
            { tell?.Invoke($"{AgentBridge.Protocol.Product.Name} can't start.\n\n{e.Message}\n\nReinstall it from its Setup, or turn off \"Install updates beside running sessions\" from a terminal:\nagent-bridge-hostw.exe slots off"); }
            return 1;
        }
    }

    internal static void Tell(string text)
    {
        if (OperatingSystem.IsWindows()) { _ = MessageBoxW(0, text, AgentBridge.Protocol.Product.Name, 0x10); }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    static extern int MessageBoxW(nint owner, string text, string caption, uint type);

    // resumed: this root was itself started for a switch (LegacySwitch, the first one on a legacy machine), so its first
    // slot launcher too leaves a stop marker standing rather than clearing a Stop asked for since as an earlier one.
    // hold: the root hostw's record of itself for its profile (HostLauncherContract.RootAliasRecord), held from before any
    // slot launcher starts until this ends, so recovery tells this profile's alias, one in flight too (#9651 IFXbI).
    public static async Task<int?> RunAsync(string image, string[] args, Func<ProcessStartInfo, Task<int>>? run = null, bool resumed = false,
        Action<string>? log = null, Func<IDisposable?>? hold = null)
    {
        image = Path.GetFullPath(image);
        var root = Path.GetDirectoryName(image)!;
        var entry = Path.GetFileName(image);
        if (entry is not ("AgentBridge.exe" or "agent-bridge-hostw.exe")
            || !File.Exists(Path.Combine(root, "Update.exe"))
            || SlotEntry.RootForPayload(root) is not null) { return null; }
        using var held = entry == "agent-bridge-hostw.exe" ? hold?.Invoke() : null;
        // Not held (another alias holds it): no slot launcher is started unrecorded, which recovery could not tell.
        if (entry == "agent-bridge-hostw.exe" && hold is not null && held is null) { throw new IOException("this profile's root-alias record is held by another launcher"); }
        // #7990: an alias an interrupted Update startup files left missing, put back before anything starts.
        try { SlotMigration.RestoreAliases(root, image, log); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        { log?.Invoke($"stable-entry restore skipped: {e.Message}"); }
        // Pruning runs beside the start, never ahead of it, and never fails it (SlotPrune).
        var prune = Task.Run(() => SlotPrune.Run(root, log ?? (_ => { })));
        // Only the root copies bootstrap. A payload's ordinary hostw retains its supervisor role.
        // A slot launcher hands host.restart back as Switch (HostLauncherContract): the pointer is
        // read again and the active slot's launcher started, exactly once for each Switch, after
        // the old one has ended and its slot lease is let go.
        while (true)
        {
            int code;
            using (var launch = SlotEntry.Resolve(root, entry, log))
            {
                var info = new ProcessStartInfo(launch.Executable)
                {
                    UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = launch.Directory
                };
                foreach (var arg in args) { info.ArgumentList.Add(arg); }
                if (entry == "agent-bridge-hostw.exe") { info.Environment[AgentBridge.Local.HostLauncherContract.StableEntryVariable] = resumed ? "switch" : "1"; }
                code = await (run ?? Start)(info).ConfigureAwait(false);
            }
            if (entry != "agent-bridge-hostw.exe" || code != AgentBridge.Local.HostLauncherContract.Switch) { await prune.ConfigureAwait(false); return code; }
            resumed = true;
        }
    }

    static async Task<int> Start(ProcessStartInfo info)
    {
        using var child = ProcessLaunch.Start(info) ?? throw new InvalidOperationException("Stable entry did not start.");
        await child.WaitForExitAsync().ConfigureAwait(false);
        return child.ExitCode;
    }
}
