using System.Diagnostics;
using AgentBridge.App.Core;
using AgentBridge.Host.Core.Processes;

namespace AgentBridge.HostLauncher;

public static class StableEntryMode
{
    internal static async Task<int?> RunGuardedAsync(string? image, string[] args, Action<string> log,
        Func<ProcessStartInfo, Task<int>>? run = null, bool resumed = false)
    {
        try
        {
            return await RunAsync(image ?? throw new InvalidOperationException("Missing launcher image path."),
                args, run, resumed, log).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or InvalidDataException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
        {
            log($"stable-entry failed: {e.GetType().Name}: {e.Message}");
            return 1;
        }
    }

    // resumed: this root was itself started for a switch (LegacySwitch, the first one on a legacy machine), so its first
    // slot launcher too leaves a stop marker standing rather than clearing a Stop asked for since as an earlier one.
    public static async Task<int?> RunAsync(string image, string[] args, Func<ProcessStartInfo, Task<int>>? run = null, bool resumed = false,
        Action<string>? log = null)
    {
        image = Path.GetFullPath(image);
        var root = Path.GetDirectoryName(image)!;
        var entry = Path.GetFileName(image);
        if (entry is not ("AgentBridge.exe" or "agent-bridge-hostw.exe")
            || !File.Exists(Path.Combine(root, "Update.exe"))
            || SlotEntry.RootForPayload(root) is not null) { return null; }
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
